namespace BatteryMonitor.Controls;

/// <summary>
/// 原生 WinForms GDI+ 双缓冲实时温度曲线控件（零外部图表库依赖）：
/// - 支持最多 4 通道同时绘制最近 120 帧温度曲线
/// - 内置 45℃（预警虚线）与 60℃（严重超温虚线）
/// </summary>
public sealed class TempChartPanel : Control
{
    private const int MaxPoints = 120;
    private const double MinTemp = 15.0;
    private const double MaxTemp = 85.0;

    private static readonly Dictionary<int, (string Label, Color Color)> ChannelStyles = new()
    {
        [1] = ("CH-01", Color.FromArgb(0, 122, 204)),
        [2] = ("CH-02", Color.FromArgb(16, 155, 95)),
        [3] = ("CH-03", Color.FromArgb(217, 119, 6)),
        [4] = ("CH-04", Color.FromArgb(147, 51, 234)),
    };

    private readonly Dictionary<int, Queue<double>> _series = new();

    public TempChartPanel()
    {
        DoubleBuffered = true; // 开启双缓冲，防止高频重绘闪烁
        ResizeRedraw = true;
        BackColor = Color.White;
        Font = new Font("Segoe UI", 8.5f);
    }

    public void AddPoint(int channelId, double tempC)
    {
        if (!_series.TryGetValue(channelId, out var q))
        {
            q = new Queue<double>(MaxPoints + 1);
            _series[channelId] = q;
        }
        q.Enqueue(tempC);
        while (q.Count > MaxPoints)
            q.Dequeue();
        Invalidate(); // 触发重绘
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;

        int left = 46, right = 14, top = 26, bottom = 18;
        int w = Math.Max(40, Width - left - right);
        int h = Math.Max(40, Height - top - bottom);

        // 边框与背景
        using (var borderPen = new Pen(Color.FromArgb(210, 218, 226)))
            g.DrawRectangle(borderPen, left, top, w, h);

        // Y 轴网格与刻度（20, 30, 40, 50, 60, 70, 80）
        using var gridPen = new Pen(Color.FromArgb(236, 240, 244));
        using var labelBrush = new SolidBrush(Color.FromArgb(95, 107, 122));
        for (int t = 20; t <= 80; t += 10)
        {
            float y = ToY(t, top, h);
            g.DrawLine(gridPen, left, y, left + w, y);
            var text = $"{t}℃";
            var sz = g.MeasureString(text, Font);
            g.DrawString(text, Font, labelBrush, left - sz.Width - 4, y - sz.Height / 2f);
        }

        // 45℃ 预警线与 60℃ 严重线
        DrawThreshold(g, 45.0, "45℃ 预警", Color.FromArgb(234, 138, 12), left, top, w, h);
        DrawThreshold(g, 60.0, "60℃ 严重", Color.FromArgb(220, 38, 38), left, top, w, h);

        // 顶部图例
        float lx = left;
        foreach (var kv in ChannelStyles)
        {
            using var b = new SolidBrush(kv.Value.Color);
            g.FillRectangle(b, lx, 8, 12, 8);
            g.DrawString(kv.Value.Label, Font, labelBrush, lx + 15, 4);
            lx += 68;
        }
        g.DrawString("实时温度曲线（最近 120 帧）", Font, labelBrush, Math.Max(lx + 10, Width - 185), 4);

        // 绘制各通道折线
        foreach (var kv in _series.OrderBy(x => x.Key))
        {
            var pts = kv.Value.ToArray();
            if (pts.Length < 2) continue;

            var color = ChannelStyles.TryGetValue(kv.Key, out var st) ? st.Color : Color.SteelBlue;
            var screenPts = new PointF[pts.Length];
            for (int i = 0; i < pts.Length; i++)
            {
                float x = left + (float)i / (MaxPoints - 1) * w;
                screenPts[i] = new PointF(x, ToY(pts[i], top, h));
            }
            using var pen = new Pen(color, 1.8f);
            g.DrawLines(pen, screenPts);
        }
    }

    private void DrawThreshold(Graphics g, double temp, string label, Color color, int left, int top, int w, int h)
    {
        float y = ToY(temp, top, h);
        using var pen = new Pen(color, 1.2f) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dash };
        g.DrawLine(pen, left, y, left + w, y);
        using var brush = new SolidBrush(color);
        g.DrawString(label, Font, brush, left + w - 58, y - 15);
    }

    private static float ToY(double temp, int top, int h)
    {
        double clamped = Math.Clamp(temp, MinTemp, MaxTemp);
        double ratio = (clamped - MinTemp) / (MaxTemp - MinTemp);
        return top + (float)((1.0 - ratio) * h);
    }
}
