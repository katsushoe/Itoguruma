using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace Itoguruma.Viewer;

/// <summary>
/// タスクトレイ用に、アプリアイコンの右下へMCPサーバー状態のランプを重ねたアイコンを作り、保持します。
/// ランプの色はメニューのLED（<see cref="StatusLed"/>）と同じです。
/// </summary>
internal sealed class TrayIcons : IDisposable
{
    private readonly Icon _base;
    private readonly Icon _running;
    private readonly Icon _notResponding;
    private readonly Icon _error;
    private readonly Icon _stopped;

    public TrayIcons()
    {
        var size = SystemInformation.SmallIconSize;
        using (var stream = typeof(TrayIcons).Assembly.GetManifestResourceStream("Itoguruma.ico")
            ?? throw new InvalidOperationException("The Itoguruma icon resource is missing."))
            _base = new Icon(stream, size);
        _running = WithLamp(_base, size, StatusLed.ColorFor(ServerState.Running));
        _notResponding = WithLamp(_base, size, StatusLed.ColorFor(ServerState.NotResponding));
        _error = WithLamp(_base, size, StatusLed.ColorFor(ServerState.Error));
        _stopped = WithLamp(_base, size, StatusLed.ColorFor(ServerState.Stopped));
    }

    /// <summary>
    /// 状態に対応するアイコンを返します。未確認（null）はランプなしのアプリアイコンです。
    /// 返したアイコンは破棄しないでください。
    /// </summary>
    public Icon For(ServerStatus? status) => status?.State switch
    {
        ServerState.Running => _running,
        ServerState.NotResponding => _notResponding,
        ServerState.Error => _error,
        ServerState.Stopped => _stopped,
        _ => _base
    };

    /// <summary>
    /// アイコンを描き、右下に白い縁取り付きの単色の円形ランプを重ねた画像を作ります。
    /// Moyai・Kotodama・Yosugaのトレイと同じ描き方です（直径は幅の半分で最小7px、縁は直径の1/7で最小1px）。
    /// </summary>
    internal static Bitmap DrawWithLamp(Icon application, Size size, Color color)
    {
        var bitmap = new Bitmap(size.Width, size.Height);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.Clear(Color.Transparent);
        graphics.DrawIcon(application, new Rectangle(Point.Empty, size));
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var diameter = Math.Max(7f, size.Width * 0.5f);
        var area = new RectangleF(size.Width - diameter, size.Height - diameter, diameter, diameter);
        using (var ring = new SolidBrush(Color.White)) graphics.FillEllipse(ring, area);
        var border = Math.Max(1f, diameter / 7f);
        area.Inflate(-border, -border);
        using (var fill = new SolidBrush(color)) graphics.FillEllipse(fill, area);
        return bitmap;
    }

    private static Icon WithLamp(Icon application, Size size, Color color)
    {
        using var bitmap = DrawWithLamp(application, size, color);
        var handle = bitmap.GetHicon();
        try
        {
            using var temporary = Icon.FromHandle(handle);
            return (Icon)temporary.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    public void Dispose()
    {
        _base.Dispose();
        _running.Dispose();
        _notResponding.Dispose();
        _error.Dispose();
        _stopped.Dispose();
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr handle);
}
