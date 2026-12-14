namespace Itoguruma.Viewer;

/// <summary>
/// トレイアイコンにマウスを重ねたときの状態確認を間引きます。
/// マウス移動のたびに確認すると無駄が多いため、前回の確認から一定時間たった場合だけ確認します。
/// </summary>
internal sealed class ServerStatusRefreshGate(TimeSpan minimumInterval)
{
    private DateTime? _lastUtc;

    /// <summary>確認してよければ記録してtrueを返します。前回から <c>minimumInterval</c> 未満ならfalseです。</summary>
    public bool TryEnter(DateTime nowUtc)
    {
        if (_lastUtc is { } last && nowUtc - last < minimumInterval && nowUtc >= last) return false;
        _lastUtc = nowUtc;
        return true;
    }
}
