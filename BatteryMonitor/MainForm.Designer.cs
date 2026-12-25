#nullable enable
namespace BatteryMonitor;

partial class MainForm
{
    private System.ComponentModel.IContainer? components = null;
    private DataGridView dgvChannels = null!;
    private TextBox txtLog = null!;
    private Button btnStartSim = null!;
    private Button btnStartAll = null!;
    private Button btnStopAll = null!;
    private Button btnModeNormal = null!;
    private Button btnModeHeat = null!;
    private Button btnModeFault = null!;
    private Button btnOpenLogs = null!;
    private System.Windows.Forms.Timer uiTimer = null!;

    protected override void Dispose(bool disposing)
    {
        if (disposing && components is not null)
            components.Dispose();
        base.Dispose(disposing);
    }

    private void InitializeComponent()
    {
        components = new System.ComponentModel.Container();
        dgvChannels = new DataGridView();
        txtLog = new TextBox();
        btnStartSim = new Button();
        btnStartAll = new Button();
        btnStopAll = new Button();
        btnModeNormal = new Button();
        btnModeHeat = new Button();
        btnModeFault = new Button();
        btnOpenLogs = new Button();
        uiTimer = new System.Windows.Forms.Timer(components);

        // 顶部按钮栏：启用 AutoSize + WrapContents，避免 150% DPI 下文字被裁切
        var topPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(8, 8, 8, 6),
            WrapContents = true
        };

        void StyleBtn(Button b, string text, EventHandler onClick)
        {
            b.Text = text;
            b.AutoSize = true;
            b.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            b.MinimumSize = new Size(88, 34);
            b.Padding = new Padding(8, 4, 8, 4);
            b.Margin = new Padding(0, 0, 8, 4);
            b.Click += onClick;
        }

        StyleBtn(btnStartSim, "启动模拟 PLC (5021-5023)", btnStartSim_Click);
        StyleBtn(btnStartAll, "启动采集", btnStartAll_Click);
        StyleBtn(btnStopAll, "停止采集", btnStopAll_Click);
        StyleBtn(btnModeNormal, "设为正常(0)", btnModeNormal_Click);
        StyleBtn(btnModeHeat, "设为加热(1)", btnModeHeat_Click);
        StyleBtn(btnModeFault, "设为故障(2)", btnModeFault_Click);
        StyleBtn(btnOpenLogs, "打开日志目录", btnOpenLogs_Click);

        topPanel.Controls.AddRange(new Control[]
        {
            btnStartSim, btnStartAll, btnStopAll,
            btnModeNormal, btnModeHeat, btnModeFault,
            btnOpenLogs
        });

        // 通道表格：列头与行高自适应 DPI
        dgvChannels.Dock = DockStyle.Top;
        dgvChannels.Height = 230;
        dgvChannels.AllowUserToAddRows = false;
        dgvChannels.AllowUserToDeleteRows = false;
        dgvChannels.ReadOnly = true;
        dgvChannels.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        dgvChannels.MultiSelect = false;
        dgvChannels.RowHeadersVisible = false;
        dgvChannels.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize;
        dgvChannels.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells;
        dgvChannels.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        dgvChannels.Columns.Add("colName", "通道名称");
        dgvChannels.Columns.Add("colEndpoint", "地址");
        dgvChannels.Columns.Add("colState", "状态");
        dgvChannels.Columns.Add("colTemp", "温度");
        dgvChannels.Columns.Add("colVolt", "电压");
        dgvChannels.Columns.Add("colRaw", "原始温度");
        dgvChannels.Columns.Add("colMode", "模式");
        dgvChannels.Columns.Add("colOk", "成功帧");
        dgvChannels.Columns.Add("colFail", "失败帧");
        dgvChannels.Columns.Add("colAlarm", "告警");
        dgvChannels.Columns.Add("colTime", "更新时间");
        dgvChannels.Columns.Add("colErr", "最近异常");

        dgvChannels.Columns[0].FillWeight = 130; // 通道名称加宽
        dgvChannels.Columns[1].FillWeight = 120; // 地址加宽
        dgvChannels.Columns[2].FillWeight = 90;  // 状态
        dgvChannels.Columns[9].FillWeight = 55;  // 告警数
        dgvChannels.Columns[11].FillWeight = 160; // 最近异常加宽

        txtLog.Dock = DockStyle.Fill;
        txtLog.Multiline = true;
        txtLog.ReadOnly = true;
        txtLog.ScrollBars = ScrollBars.Vertical;
        txtLog.Font = new Font("Consolas", 9.5f);

        uiTimer.Interval = 200;
        uiTimer.Tick += uiTimer_Tick;

        AutoScaleMode = AutoScaleMode.Dpi;
        Text = "BatteryMonitor - 多通道电池监控上位机（阶段 2）";
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(1240, 660);
        Controls.Add(txtLog);
        Controls.Add(dgvChannels);
        Controls.Add(topPanel);
    }
}