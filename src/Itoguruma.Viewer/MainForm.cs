using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using Itoguruma.Core;

namespace Itoguruma.Viewer;

public sealed class MainForm : Form
{
    private ViewerSettings _settings = ViewerSettings.Load();
    private readonly NotifyIcon _notifyIcon = new();
    private readonly bool _startHidden;
    private bool _allowClose;
    private bool _checkingForUpdates;
    private readonly ServerController _serverController = new(
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..")),
        Environment.GetEnvironmentVariable("ITOGURUMA_CONFIG_DIR")
            ?? Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "config")));
    private readonly ToolStripMenuItem _serverMenu = new();
    private readonly ToolStripMenuItem _serverStatusItem = new() { Enabled = false };
    private readonly ToolStripMenuItem _serverStartItem = new();
    private readonly ToolStripMenuItem _serverStopItem = new();
    private bool _serverOperationRunning;
    private readonly StatusLed _statusLed = new();
    private readonly TrayIcons _trayIcons = new();
    // 状態の変化を早く反映するため、5秒ごとに確認します（確認先はこのPC上のHealthだけです）。
    private readonly System.Windows.Forms.Timer _serverStatusTimer = new() { Interval = 5000 };
    // トレイアイコンにマウスを重ねたときの確認は、2秒に1回までにします。
    private readonly ServerStatusRefreshGate _trayHoverRefreshGate = new(TimeSpan.FromSeconds(2));
    private bool _serverStatusRefreshing;
    private bool _serverStatusNotifyPending;
    // NotifyIcon.Textは127文字を超えると例外になります。
    private const int MaximumTrayTextLength = 127;
    private readonly TextBox _databasePath = new()
    {
        Dock = DockStyle.Fill,
        ReadOnly = true,
        BackColor = SystemColors.Control,
        BorderStyle = BorderStyle.FixedSingle,
        TabStop = false
    };
    private readonly ComboBox _typeFilter = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 130 };
    private readonly ComboBox _agentFilter = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 150 };
    private readonly TextBox _searchText = new() { Width = 220 };
    private readonly NumericUpDown _limit = new() { Minimum = 1, Maximum = 5000, Value = 500, Width = 75 };
    private readonly CheckBox _autoRefresh = new() { Checked = true, AutoSize = true };
    private readonly NumericUpDown _interval = new() { Minimum = 1, Maximum = 60, Value = 2, Width = 55 };
    private readonly Label _summary = new() { AutoSize = true, Padding = new(8, 7, 0, 0) };
    private readonly Label _state = new() { AutoSize = true, ForeColor = Color.DimGray, Padding = new(8, 7, 0, 0) };
    private readonly DataGridView _messages = new()
    {
        Dock = DockStyle.Fill,
        ReadOnly = true,
        AllowUserToAddRows = false,
        AllowUserToDeleteRows = false,
        MultiSelect = false,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        AutoGenerateColumns = false,
        RowHeadersVisible = false
    };
    private readonly TextBox _details = new()
    {
        Dock = DockStyle.Fill,
        Multiline = true,
        ReadOnly = true,
        ScrollBars = ScrollBars.Both,
        Font = new Font(FontFamily.GenericMonospace, 10),
        WordWrap = false
    };
    private readonly System.Windows.Forms.Timer _timer = new();
    private IReadOnlyList<MonitoredMessage> _displayedMessages = [];
    private bool _refreshing;

    public MainForm(string? databasePath, bool startHidden, Icon icon)
    {
        Icon = icon;
        _startHidden = startHidden;
        Text = $"Itoguruma Message Viewer {ProductInfo.Version}";
        Width = 1280;
        Height = 760;
        MinimumSize = new(900, 560);
        StartPosition = FormStartPosition.CenterScreen;
        _databasePath.Text = databasePath ?? ResolveDefaultDatabasePath();
        _searchText.PlaceholderText = L("Body, thread, or message ID", "本文・thread・message ID");
        _autoRefresh.Text = L("Auto refresh", "自動更新");
        _typeFilter.Items.AddRange([L("All", "すべて"), "message", "notification", "system", "change_request"]);
        _typeFilter.SelectedIndex = 0;
        _agentFilter.Items.Add(L("All", "すべて"));
        _agentFilter.SelectedIndex = 0;
        ConfigureGrid();
        Controls.Add(BuildLayout());
        ConfigureTray();
        _notifyIcon.Visible = true;
        _serverStatusTimer.Tick += async (_, _) => await RefreshServerStatusAsync(notify: false);
        _serverStatusTimer.Start();

        _timer.Interval = 2000;
        _timer.Tick += async (_, _) => await RefreshAsync();
        _timer.Start();
        Shown += async (_, _) =>
        {
            if (_startHidden) Hide();
            try { StartupRegistration.Synchronize(_settings.StartWithWindows, Application.ExecutablePath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                _state.Text = L("Startup setting could not be applied", "スタートアップ設定を適用できませんでした");
                _details.Text = ex.Message;
            }
            await RefreshServerStatusAsync(notify: false);
            await RefreshAsync();
            if (_settings.AutoUpdate) _ = CheckForUpdatesAsync(showNoUpdate: false);
        };
        FormClosing += (_, e) =>
        {
            if (_allowClose || e.CloseReason != CloseReason.UserClosing) return;
            e.Cancel = true;
            Hide();
        };
        Resize += (_, _) =>
        {
            if (WindowState != FormWindowState.Minimized) return;
            Hide();
            WindowState = FormWindowState.Normal;
        };
        FormClosed += (_, _) =>
        {
            _timer.Stop();
            _serverStatusTimer.Stop();
            _serverStatusTimer.Dispose();
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _statusLed.Dispose();
            _trayIcons.Dispose();
        };
        _messages.SelectionChanged += (_, _) => ShowSelectedMessage();
        _messages.CellDoubleClick += ShowMessageDetails;
        _interval.ValueChanged += (_, _) => _timer.Interval = decimal.ToInt32(_interval.Value) * 1000;
        _autoRefresh.CheckedChanged += (_, _) => _timer.Enabled = _autoRefresh.Checked;
    }

    private Control BuildLayout()
    {
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3, ColumnCount = 1 };
        root.RowStyles.Add(new(SizeType.AutoSize));
        root.RowStyles.Add(new(SizeType.AutoSize));
        root.RowStyles.Add(new(SizeType.Percent, 100));

        var database = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 5, Padding = new(8, 8, 8, 2) };
        database.ColumnStyles.Add(new(SizeType.AutoSize));
        database.ColumnStyles.Add(new(SizeType.AutoSize));
        database.ColumnStyles.Add(new(SizeType.Percent, 100));
        database.ColumnStyles.Add(new(SizeType.AutoSize));
        database.ColumnStyles.Add(new(SizeType.AutoSize));
        database.Controls.Add(new Label { Text = "SQLite DB", AutoSize = true, Padding = new(0, 7, 8, 0) }, 0, 0);
        database.Controls.Add(_databasePath, 1, 0);
        var browse = new Button { Text = L("Browse...", "参照..."), AutoSize = true };
        browse.Click += (_, _) => BrowseDatabase();
        database.Controls.Add(browse, 2, 0);
        var refresh = new Button { Text = L("Refresh", "更新"), AutoSize = true };
        refresh.Click += async (_, _) => await RefreshAsync();
        database.Controls.Add(refresh, 3, 0);
        var settings = new Button { Text = L("Settings...", "設定..."), AutoSize = true };
        settings.Click += (_, _) => ShowSettings();
        database.Controls.Add(settings, 4, 0);

        var filters = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new(8, 2, 8, 6), WrapContents = true };
        filters.Controls.AddRange([
            LabelFor(L("Type", "種別")), _typeFilter, LabelFor("Agent"), _agentFilter,
            LabelFor(L("Search", "検索")), _searchText, LabelFor(L("Limit", "最大件数")), _limit,
            _autoRefresh, LabelFor(L("Interval (sec)", "間隔(秒)")), _interval, _summary, _state
        ]);

        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 430 };
        split.Panel1.Controls.Add(_messages);
        split.Panel2.Controls.Add(_details);
        root.Controls.Add(database, 0, 0);
        root.Controls.Add(filters, 0, 1);
        root.Controls.Add(split, 0, 2);
        return root;
    }

    private void ConfigureTray()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add(L("Open", "開く"), null, (_, _) => ShowWindow());
        menu.Items.Add(L("Settings...", "設定..."), null, (_, _) => ShowSettings());
        menu.Items.Add(L("Check for updates", "更新を確認"), null, async (_, _) => await CheckForUpdatesAsync(showNoUpdate: true));
        menu.Items.Add(new ToolStripSeparator());
        _serverMenu.Text = L("MCP server", "MCPサーバー");
        _serverStartItem.Text = L("Start", "起動");
        _serverStartItem.Click += async (_, _) => await RunServerOperationAsync(start: true);
        _serverStopItem.Text = L("Stop", "停止");
        _serverStopItem.Click += async (_, _) => await RunServerOperationAsync(start: false);
        var checkItem = new ToolStripMenuItem(L("Check status", "状態を確認"));
        checkItem.Click += async (_, _) => await RefreshServerStatusAsync(notify: true);
        _serverMenu.DropDownItems.AddRange([_serverStatusItem, new ToolStripSeparator(), checkItem, _serverStartItem, _serverStopItem]);
        _serverMenu.DropDownOpening += async (_, _) => await RefreshServerStatusAsync(notify: false);
        ShowServerStatus(null);
        menu.Items.Add(_serverMenu);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(L("Exit", "終了"), null, (_, _) => ExitApplication());
        // 右クリックでメニューを開いたときと、アイコンにマウスを重ねたときにも、すぐ状態を確認します。
        menu.Opening += async (_, _) => await RefreshServerStatusAsync(notify: false);
        _notifyIcon.MouseMove += async (_, _) =>
        {
            if (_trayHoverRefreshGate.TryEnter(DateTime.UtcNow)) await RefreshServerStatusAsync(notify: false);
        };
        _notifyIcon.ContextMenuStrip = menu;
        _notifyIcon.DoubleClick += (_, _) => ShowWindow();
    }

    private async Task RefreshServerStatusAsync(bool notify)
    {
        // 定期確認とメニュー操作が重なったときは、実行中の確認に任せます。
        // 利用者が「状態を確認」を選んだ場合は、その確認の結果で通知します。
        if (notify) _serverStatusNotifyPending = true;
        if (_serverOperationRunning || _serverStatusRefreshing) return;
        _serverStatusRefreshing = true;
        ServerStatus status;
        try { status = await _serverController.GetStatusAsync(); }
        finally { _serverStatusRefreshing = false; }
        if (_serverOperationRunning) return;
        ShowServerStatus(status);
        notify = _serverStatusNotifyPending;
        _serverStatusNotifyPending = false;
        if (notify)
            _notifyIcon.ShowBalloonTip(3000, "Itoguruma", DescribeServerStatus(status),
                status.State == ServerState.Running ? ToolTipIcon.Info : ToolTipIcon.Warning);
    }

    private async Task RunServerOperationAsync(bool start)
    {
        if (_serverOperationRunning) return;
        if (!start && MessageBox.Show(
                L("Stopping the MCP server disconnects every Codex and Claude Code session that uses Itoguruma until it is started again. Stop the server?",
                  "MCPサーバーを停止すると、再び起動するまでItogurumaを使うCodexとClaude Codeのすべてのセッションが切断されます。停止しますか？"),
                "Itoguruma", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;
        _serverOperationRunning = true;
        _serverStatusItem.Text = start ? L("Status: starting...", "状態: 起動中...") : L("Status: stopping...", "状態: 停止中...");
        _serverStartItem.Enabled = _serverStopItem.Enabled = false;
        ServerStatus status;
        try
        {
            status = start ? await _serverController.StartAsync() : await _serverController.StopAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _state.Text = start ? L("Server start failed", "サーバーの起動に失敗しました") : L("Server stop failed", "サーバーの停止に失敗しました");
            _details.Text = ex.Message;
            _notifyIcon.ShowBalloonTip(4000, "Itoguruma", _state.Text + L(". Open the viewer for details.", "。詳細はViewerを開いてください。"), ToolTipIcon.Error);
            status = new(ServerState.Error, null);
        }
        finally
        {
            _serverOperationRunning = false;
        }
        ShowServerStatus(status);
        var succeeded = start ? status.State == ServerState.Running : status.State == ServerState.Stopped;
        _notifyIcon.ShowBalloonTip(3000, "Itoguruma", DescribeServerStatus(status),
            succeeded ? ToolTipIcon.Info : ToolTipIcon.Warning);
    }

    private void ShowServerStatus(ServerStatus? status)
    {
        _serverStatusItem.Text = status is null ? L("Status: unknown", "状態: 未確認") : DescribeServerStatus(status);
        _serverStatusItem.Image = _serverMenu.Image = _statusLed.For(status);
        _notifyIcon.Icon = _trayIcons.For(status);
        var trayText = status is null ? "Itoguruma" : "Itoguruma - " + DescribeServerStatus(status);
        _notifyIcon.Text = trayText.Length > MaximumTrayTextLength ? trayText[..MaximumTrayTextLength] : trayText;
        _serverStartItem.Enabled = status?.State != ServerState.Running;
        _serverStopItem.Enabled = status?.State != ServerState.Stopped;
    }

    private static string DescribeServerStatus(ServerStatus status) => status.State switch
    {
        ServerState.Running => string.IsNullOrEmpty(status.Version)
            ? L("MCP server: running", "MCPサーバー: 稼働中")
            : L($"MCP server: running ({status.Version})", $"MCPサーバー: 稼働中（{status.Version}）"),
        ServerState.NotResponding => L("MCP server: not responding", "MCPサーバー: 応答なし"),
        ServerState.Error => L("MCP server: error", "MCPサーバー: エラー"),
        _ => L("MCP server: stopped", "MCPサーバー: 停止中")
    };

    private void ShowWindow()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    private void ShowSettings()
    {
        using var dialog = new ViewerSettingsForm(_settings);
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        _settings = dialog.Result;
    }

    private void ExitApplication()
    {
        _allowClose = true;
        Close();
    }

    private async Task CheckForUpdatesAsync(bool showNoUpdate)
    {
        if (_checkingForUpdates) return;
        _checkingForUpdates = true;
        try
        {
            var installed = await new ReleaseUpdater().InstallUpdateIfAvailableAsync();
            if (installed)
            {
                _notifyIcon.ShowBalloonTip(4000, "Itoguruma", L("An update is being installed.", "更新をインストールしています。"), ToolTipIcon.Info);
                _allowClose = true;
                Close();
            }
            else if (showNoUpdate)
            {
                _notifyIcon.ShowBalloonTip(3000, "Itoguruma", L("Itoguruma is up to date.", "Itogurumaは最新です。"), ToolTipIcon.Info);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidDataException or JsonException or IOException or UnauthorizedAccessException or System.Security.SecurityException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _state.Text = L("Update check failed", "更新確認に失敗しました");
            _details.Text = ex.Message;
            if (showNoUpdate)
                _notifyIcon.ShowBalloonTip(4000, "Itoguruma", L("The update check failed. Open the viewer for details.", "更新を確認できませんでした。詳細はViewerを開いてください。"), ToolTipIcon.Warning);
        }
        finally
        {
            _checkingForUpdates = false;
        }
    }

    private void ConfigureGrid()
    {
        AddColumn("CreatedAtLocal", L("Date", "日時"), 145);
        AddColumn("DeliveryStatus", L("Status", "状態"), 70);
        AddColumn("SenderAgentId", L("From", "送信元"), 110);
        AddColumn("Provider", "Provider", 90);
        AddColumn("RecipientAgentId", L("To", "宛先"), 110);
        AddColumn("ThreadId", "Thread", 150);
        AddColumn("MessageType", L("Type", "種別"), 75);
        AddColumn("BodyPreview", L("Body", "本文"), 420, DataGridViewAutoSizeColumnMode.Fill);
        _messages.CellFormatting += (_, e) =>
        {
            if (_messages.Columns[e.ColumnIndex].DataPropertyName != "DeliveryStatus" || e.Value is not string status) return;
            e.CellStyle ??= new DataGridViewCellStyle();
            e.CellStyle.ForeColor = status switch
            {
                "pending" => Color.DarkOrange,
                "leased" => Color.RoyalBlue,
                "acked" => Color.SeaGreen,
                _ => Color.Black
            };
        };
    }

    private void AddColumn(string property, string title, int width,
        DataGridViewAutoSizeColumnMode sizeMode = DataGridViewAutoSizeColumnMode.None) =>
        _messages.Columns.Add(new DataGridViewTextBoxColumn
        {
            DataPropertyName = property,
            HeaderText = title,
            Width = width,
            AutoSizeMode = sizeMode
        });

    private async Task RefreshAsync()
    {
        if (_refreshing) return;
        _refreshing = true;
        try
        {
            var monitor = new SqliteMessageMonitor(_databasePath.Text.Trim());
            var query = new MessageMonitorQuery(
                "pending", SelectedValue(_agentFilter),
                _searchText.Text, SelectedValue(_typeFilter), decimal.ToInt32(_limit.Value));
            var snapshot = await monitor.LoadAsync(query);
            UpdateAgentFilter(snapshot.AgentIds);
            UpdateMessages(snapshot.Messages);
            SetText(_summary, L($"Undelivered {snapshot.PendingCount}", $"未配信 {snapshot.PendingCount}件"));
            SetText(_state, L($"{snapshot.Messages.Count} items", $"{snapshot.Messages.Count}件"));
        }
        catch (Exception ex)
        {
            _state.Text = L("Load failed", "読込失敗");
            _details.Text = ex.Message;
        }
        finally
        {
            _refreshing = false;
        }
    }

    private void UpdateAgentFilter(IReadOnlyList<string> agentIds)
    {
        var all = L("All", "すべて");
        var items = new[] { all }.Concat(agentIds).ToArray();
        var currentItems = _agentFilter.Items.Cast<object>().Select(x => x.ToString() ?? string.Empty);
        if (currentItems.SequenceEqual(items, StringComparer.Ordinal)) return;

        var selected = _agentFilter.SelectedItem?.ToString();
        _agentFilter.BeginUpdate();
        try
        {
            _agentFilter.Items.Clear();
            _agentFilter.Items.AddRange(items);
            _agentFilter.SelectedItem = selected is not null && _agentFilter.Items.Contains(selected) ? selected : all;
        }
        finally
        {
            _agentFilter.EndUpdate();
        }
    }

    private void UpdateMessages(IReadOnlyList<MonitoredMessage> messages)
    {
        if (_displayedMessages.SequenceEqual(messages)) return;

        var selected = (_messages.CurrentRow?.DataBoundItem as MessageRow)?.Source;
        var firstDisplayedIndex = _messages.FirstDisplayedScrollingRowIndex;
        _displayedMessages = messages.ToArray();
        _messages.DataSource = new BindingList<MessageRow>(_displayedMessages.Select(x => new MessageRow(x)).ToList());

        if (selected is not null)
        {
            var row = _messages.Rows.Cast<DataGridViewRow>().FirstOrDefault(x =>
                x.DataBoundItem is MessageRow item &&
                item.Source.MessageId == selected.MessageId &&
                item.Source.RecipientAgentId == selected.RecipientAgentId);
            if (row is not null) _messages.CurrentCell = row.Cells[0];
        }
        if (firstDisplayedIndex >= 0 && firstDisplayedIndex < _messages.RowCount)
        {
            _messages.FirstDisplayedScrollingRowIndex = firstDisplayedIndex;
        }
        ShowSelectedMessage();
    }

    private static void SetText(Control control, string text)
    {
        if (!string.Equals(control.Text, text, StringComparison.Ordinal)) control.Text = text;
    }

    private void BrowseDatabase()
    {
        using var dialog = new OpenFileDialog
        {
            Filter = "SQLite database (*.db)|*.db|All files (*.*)|*.*",
            FileName = Path.GetFileName(_databasePath.Text),
            InitialDirectory = Path.GetDirectoryName(_databasePath.Text)
        };
        if (dialog.ShowDialog(this) == DialogResult.OK) _databasePath.Text = dialog.FileName;
    }

    private void ShowSelectedMessage()
    {
        if (_messages.CurrentRow?.DataBoundItem is not MessageRow row)
        {
            _details.Clear();
            return;
        }
        var message = row.Source;
        _details.Text = $"""
            Message ID: {message.MessageId}
            Thread ID: {message.ThreadId}
            From: {message.SenderAgentId}
            Provider: {message.Provider}
            To: {message.RecipientAgentId}
            Type: {message.MessageType}
            Status: {message.DeliveryStatus}
            Created: {Local(message.CreatedAt)}
            Lease until: {Local(message.LeaseUntil)}
            Lease owner: {message.LeaseOwnerAgentId ?? string.Empty}
            Delivery attempts: {message.DeliveryAttemptCount}
            Delivered: {Local(message.DeliveredAt)}
            Acknowledged: {Local(message.AcknowledgedAt)}
            Reply to: {message.ReplyToMessageId}
            Idempotency key: {message.IdempotencyKey}

            Body:
            {message.Body}

            Payload JSON:
            {message.PayloadJson}
            """;
    }

    private void ShowMessageDetails(object? sender, DataGridViewCellEventArgs e)
    {
        if (e.RowIndex < 0 || _messages.Rows[e.RowIndex].DataBoundItem is not MessageRow row) return;

        using var dialog = new MessageDetailsForm(row.Source);
        dialog.ShowDialog(this);
    }

    private static Label LabelFor(string text) => new() { Text = text, AutoSize = true, Padding = new(6, 7, 2, 0) };
    private static string L(string english, string japanese) => AppLocalization.Text(english, japanese);
    private static string? SelectedValue(ComboBox comboBox) =>
        comboBox.SelectedIndex <= 0 ? null : comboBox.SelectedItem?.ToString();
    private static string Local(DateTimeOffset? value) =>
        value?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? "";
    private static string ResolveDefaultDatabasePath()
    {
        var environment = Environment.GetEnvironmentVariable("ITOGURUMA_DB");
        if (!string.IsNullOrWhiteSpace(environment)) return environment;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "Itoguruma", "data", "messages.db");
    }

    private sealed class MessageRow
    {
        public MessageRow(MonitoredMessage source) => Source = source;

        public MonitoredMessage Source { get; }
        public string CreatedAtLocal => Source.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        public string DeliveryStatus => Source.DeliveryStatus;
        public string SenderAgentId => Source.SenderAgentId;
        public string Provider => Source.Provider;
        public string RecipientAgentId => Source.RecipientAgentId;
        public string ThreadId => Source.ThreadId;
        public string MessageType => Source.MessageType;
        public string BodyPreview => Source.Body.ReplaceLineEndings(" ");
    }
}
