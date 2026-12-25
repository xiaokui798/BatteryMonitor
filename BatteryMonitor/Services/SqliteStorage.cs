using System.Text.Json;
using BatteryMonitor.Models;
using Microsoft.Data.Sqlite;

namespace BatteryMonitor.Services;

public sealed record OutboxItem(long Id, int ChannelId, string PayloadJson, int RetryCount);

/// <summary>
/// SQLite 本地持久化层（WAL 模式）：
/// 1. telemetry_history —— 全量采样历史（供曲线回放/审计）
/// 2. alarm_events      —— 告警触发/恢复记录
/// 3. mes_outbox        —— 断网补传发件箱（先落盘，上传 MES 成功后再标记 sent）
/// </summary>
public sealed class SqliteStorage : IDisposable
{
    private readonly string _dbPath;
    private readonly string _connStr;
    private readonly object _lock = new();
    private long _historyCount;
    private long _alarmCount;
    private long _pendingOutboxCount;

    public string DbPath => _dbPath;

    public SqliteStorage(string? dbPath = null)
    {
        _dbPath = dbPath ?? Path.Combine(AppContext.BaseDirectory, "data", "battery.db");
        Directory.CreateDirectory(Path.GetDirectoryName(_dbPath)!);
        _connStr = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();

        InitSchema();
    }

    private SqliteConnection OpenConn()
    {
        var conn = new SqliteConnection(_connStr);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=3000;";
        cmd.ExecuteNonQuery();
        return conn;
    }

    private void InitSchema()
    {
        lock (_lock)
        {
            using var conn = OpenConn();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS telemetry_history (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    channel_id INTEGER NOT NULL,
                    channel_name TEXT NOT NULL,
                    temp_c REAL NOT NULL,
                    volt_v REAL NOT NULL,
                    raw_bat_c REAL NOT NULL,
                    mode INTEGER NOT NULL,
                    state TEXT NOT NULL,
                    ts TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_history_ch_id ON telemetry_history(channel_id, id DESC);

                CREATE TABLE IF NOT EXISTS alarm_events (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    channel_id INTEGER NOT NULL,
                    channel_name TEXT NOT NULL,
                    code TEXT NOT NULL,
                    level TEXT NOT NULL,
                    is_active INTEGER NOT NULL,
                    val REAL NOT NULL,
                    message TEXT NOT NULL,
                    ts TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS mes_outbox (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    channel_id INTEGER NOT NULL,
                    payload_json TEXT NOT NULL,
                    status INTEGER NOT NULL DEFAULT 0,   -- 0=待发送, 1=已发送
                    retry_count INTEGER NOT NULL DEFAULT 0,
                    last_error TEXT NOT NULL DEFAULT '',
                    created_at TEXT NOT NULL,
                    sent_at TEXT
                );
                CREATE INDEX IF NOT EXISTS idx_outbox_status ON mes_outbox(status, id);
                """;
            cmd.ExecuteNonQuery();

            _historyCount = ExecuteScalarLong(conn, "SELECT COUNT(*) FROM telemetry_history");
            _alarmCount = ExecuteScalarLong(conn, "SELECT COUNT(*) FROM alarm_events");
            _pendingOutboxCount = ExecuteScalarLong(conn, "SELECT COUNT(*) FROM mes_outbox WHERE status = 0");
        }
    }

    private static long ExecuteScalarLong(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    public (long HistoryCount, long AlarmCount, long PendingOutbox) GetStats()
    {
        lock (_lock)
            return (_historyCount, _alarmCount, _pendingOutboxCount);
    }

    /// <summary>
    /// 写入一次有效采样（同时写入历史表与 MES 发件箱，保证同一事务内原子落盘）
    /// </summary>
    public void RecordSample(TelemetrySample s, bool enqueueOutbox = true)
    {
        if (s.State != DeviceState.Connected)
            return;

        string ts = s.Timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff");
        string? payload = null;
        if (enqueueOutbox)
        {
            payload = JsonSerializer.Serialize(new
            {
                deviceId = $"CH-{s.ChannelId:D2}",
                channelName = s.ChannelName,
                temp = Math.Round(s.TemperatureC, 1),
                volt = Math.Round(s.VoltageV, 2),
                rawTemp = Math.Round(s.RawBatteryC, 1),
                mode = s.Mode,
                clientTime = ts
            });
        }

        lock (_lock)
        {
            using var conn = OpenConn();
            using var tx = conn.BeginTransaction();

            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO telemetry_history(channel_id, channel_name, temp_c, volt_v, raw_bat_c, mode, state, ts)
                    VALUES ($cid, $name, $temp, $volt, $raw, $mode, $state, $ts);
                    """;
                cmd.Parameters.AddWithValue("$cid", s.ChannelId);
                cmd.Parameters.AddWithValue("$name", s.ChannelName);
                cmd.Parameters.AddWithValue("$temp", Math.Round(s.TemperatureC, 2));
                cmd.Parameters.AddWithValue("$volt", Math.Round(s.VoltageV, 3));
                cmd.Parameters.AddWithValue("$raw", Math.Round(s.RawBatteryC, 2));
                cmd.Parameters.AddWithValue("$mode", s.Mode);
                cmd.Parameters.AddWithValue("$state", s.State.ToString());
                cmd.Parameters.AddWithValue("$ts", ts);
                cmd.ExecuteNonQuery();
            }

            if (enqueueOutbox && payload is not null)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO mes_outbox(channel_id, payload_json, status, created_at)
                    VALUES ($cid, $json, 0, $ts);
                    """;
                cmd.Parameters.AddWithValue("$cid", s.ChannelId);
                cmd.Parameters.AddWithValue("$json", payload);
                cmd.Parameters.AddWithValue("$ts", ts);
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
            _historyCount++;
            if (enqueueOutbox) _pendingOutboxCount++;
        }
    }

    public void RecordAlarm(AlarmEvent ev)
    {
        lock (_lock)
        {
            using var conn = OpenConn();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO alarm_events(channel_id, channel_name, code, level, is_active, val, message, ts)
                VALUES ($cid, $name, $code, $level, $active, $val, $msg, $ts);
                """;
            cmd.Parameters.AddWithValue("$cid", ev.ChannelId);
            cmd.Parameters.AddWithValue("$name", ev.ChannelName);
            cmd.Parameters.AddWithValue("$code", ev.Code);
            cmd.Parameters.AddWithValue("$level", ev.Level.ToString());
            cmd.Parameters.AddWithValue("$active", ev.IsActive ? 1 : 0);
            cmd.Parameters.AddWithValue("$val", Math.Round(ev.Value, 2));
            cmd.Parameters.AddWithValue("$msg", ev.Message);
            cmd.Parameters.AddWithValue("$ts", ev.Timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff"));
            cmd.ExecuteNonQuery();
            _alarmCount++;
        }
    }

    public List<OutboxItem> GetPendingOutbox(int limit = 20)
    {
        var list = new List<OutboxItem>();
        lock (_lock)
        {
            using var conn = OpenConn();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, channel_id, payload_json, retry_count
                FROM mes_outbox
                WHERE status = 0
                ORDER BY id ASC
                LIMIT $limit;
                """;
            cmd.Parameters.AddWithValue("$limit", limit);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new OutboxItem(
                    reader.GetInt64(0),
                    reader.GetInt32(1),
                    reader.GetString(2),
                    reader.GetInt32(3)
                ));
            }
        }
        return list;
    }

    public void MarkOutboxSent(long id)
    {
        lock (_lock)
        {
            using var conn = OpenConn();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE mes_outbox SET status = 1, sent_at = $ts, last_error = '' WHERE id = $id AND status = 0;";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$ts", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"));
            int rows = cmd.ExecuteNonQuery();
            if (rows > 0 && _pendingOutboxCount > 0)
                _pendingOutboxCount--;
        }
    }

    public void MarkOutboxRetry(long id, string error)
    {
        lock (_lock)
        {
            using var conn = OpenConn();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE mes_outbox SET retry_count = retry_count + 1, last_error = $err WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$err", error.Length > 200 ? error[..200] : error);
            cmd.ExecuteNonQuery();
        }
    }

    public void Dispose()
    {
        // 连接均按操作短生命周期 using 释放，此处预留清理接口
    }
}
