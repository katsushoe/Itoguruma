using System.Xml;
using System.Xml.Linq;

namespace Itoguruma.Viewer;

/// <summary>Windowsサインイン時にViewerを起動するタスクの定義を作り、登録済みの定義と照合します。</summary>
internal static class StartupTaskDefinition
{
    internal const string Arguments = "--tray";
    private static readonly XNamespace Namespace = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    /// <summary>指定ユーザーのサインイン時に、一般権限でViewerを起動するタスクのXMLを作ります。</summary>
    public static string Create(string executablePath, string userSid)
    {
        var path = Path.GetFullPath(executablePath);
        XElement Element(string name, params object[] content) => new(Namespace + name, content);
        return new XDocument(
            Element("Task",
                new XAttribute("version", "1.2"),
                Element("RegistrationInfo",
                    Element("Description", "Start the Itoguruma Viewer in the notification area at sign-in.")),
                Element("Triggers",
                    Element("LogonTrigger",
                        Element("Enabled", "true"),
                        Element("UserId", userSid),
                        // エクスプローラーのトレイの準備を待ちます。
                        Element("Delay", "PT10S"))),
                Element("Principals",
                    Element("Principal",
                        new XAttribute("id", "Author"),
                        Element("UserId", userSid),
                        Element("LogonType", "InteractiveToken"),
                        Element("RunLevel", "LeastPrivilege"))),
                Element("Settings",
                    Element("MultipleInstancesPolicy", "IgnoreNew"),
                    // 既定値のままでは、バッテリー駆動時に起動せず、72時間で終了させられます。
                    Element("DisallowStartIfOnBatteries", "false"),
                    Element("StopIfGoingOnBatteries", "false"),
                    Element("IdleSettings", Element("StopOnIdleEnd", "false")),
                    Element("Enabled", "true"),
                    Element("ExecutionTimeLimit", "PT0S"),
                    // 既定の優先度7は通常より低いCPU・I/O優先度になるため、通常の優先度にします。
                    Element("Priority", "4")),
                Element("Actions",
                    new XAttribute("Context", "Author"),
                    Element("Exec",
                        Element("Command", path),
                        Element("Arguments", Arguments),
                        Element("WorkingDirectory", Path.GetDirectoryName(path)!)))))
            .ToString();
    }

    /// <summary>登録済みのタスクが、指定した実行ファイルをトレイ起動するものならtrueを返します。</summary>
    public static bool Launches(string taskXml, string executablePath)
    {
        try
        {
            var exec = XDocument.Parse(taskXml).Root?.Element(Namespace + "Actions")?.Element(Namespace + "Exec");
            return string.Equals(exec?.Element(Namespace + "Command")?.Value, Path.GetFullPath(executablePath), StringComparison.OrdinalIgnoreCase)
                && string.Equals(exec?.Element(Namespace + "Arguments")?.Value, Arguments, StringComparison.Ordinal);
        }
        catch (XmlException) { return false; }
    }
}
