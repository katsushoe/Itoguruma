using System.Runtime.InteropServices;
using System.Security.Principal;

namespace Itoguruma.Viewer;

/// <summary>Windowsのタスク スケジューラへの登録・照会・削除を、現在のユーザーの権限で行います。</summary>
internal sealed class StartupTask(string taskName)
{
    private const int CreateOrUpdate = 6;
    private const int InteractiveToken = 3;

    /// <summary>登録済みのタスクのXMLを返します。未登録ならnullです。</summary>
    public string? ReadXml() => Invoke<string?>(folder =>
    {
        try { return (string)folder.GetTask(taskName).Xml; }
        catch (FileNotFoundException) { return null; }
    });

    /// <summary>サインイン時に実行ファイルをトレイ起動するタスクを登録します。登録済みなら置き換えます。</summary>
    public void Register(string executablePath)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var xml = StartupTaskDefinition.Create(executablePath, identity.User!.Value);
        Invoke<object?>(folder =>
        {
            folder.RegisterTask(taskName, xml, CreateOrUpdate, null, null, InteractiveToken, null);
            return null;
        });
    }

    /// <summary>タスクを削除します。未登録なら何もしません。</summary>
    public void Delete() => Invoke<object?>(folder =>
    {
        try { folder.DeleteTask(taskName, 0); }
        catch (FileNotFoundException) { }
        return null;
    });

    private static T Invoke<T>(Func<dynamic, T> operation)
    {
        var type = Type.GetTypeFromProgID("Schedule.Service")
            ?? throw new IOException("The Windows Task Scheduler is not available.");
        try
        {
            dynamic service = Activator.CreateInstance(type)!;
            service.Connect();
            return operation(service.GetFolder("\\"));
        }
        catch (COMException ex) { throw new IOException(ex.Message, ex); }
    }
}
