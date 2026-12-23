using System.Xml.Linq;
using Itoguruma.Viewer;
using Xunit;

namespace Itoguruma.Tests;

public sealed class StartupTaskDefinitionTests
{
    private const string Sid = "S-1-5-21-1-2-3-1001";
    private static readonly string ViewerPath = Path.GetFullPath(Path.Combine("R&D 糸車", "itoguruma-viewer.exe"));

    [Fact]
    public void Create_StartsTheViewerInTheTrayForTheSignedInUserOnly()
    {
        var task = XDocument.Parse(StartupTaskDefinition.Create(ViewerPath, Sid));

        Assert.Equal(ViewerPath, Value(task, "Command"));
        Assert.Equal("--tray", Value(task, "Arguments"));
        Assert.Equal(Path.GetDirectoryName(ViewerPath), Value(task, "WorkingDirectory"));
        Assert.All(task.Descendants().Where(element => element.Name.LocalName == "UserId"), user => Assert.Equal(Sid, user.Value));
        Assert.Equal("LeastPrivilege", Value(task, "RunLevel"));
        Assert.Equal("InteractiveToken", Value(task, "LogonType"));
    }

    [Fact]
    public void Create_KeepsALongRunningViewerAliveOnBatteryAndAtNormalPriority()
    {
        var task = XDocument.Parse(StartupTaskDefinition.Create(ViewerPath, Sid));

        Assert.Equal("PT0S", Value(task, "ExecutionTimeLimit"));
        Assert.Equal("false", Value(task, "DisallowStartIfOnBatteries"));
        Assert.Equal("false", Value(task, "StopIfGoingOnBatteries"));
        Assert.Equal("4", Value(task, "Priority"));
    }

    [Fact]
    public void Launches_RecognizesOnlyATaskForThisInstallation()
    {
        var xml = StartupTaskDefinition.Create(ViewerPath, Sid);

        Assert.True(StartupTaskDefinition.Launches(xml, ViewerPath));
        Assert.False(StartupTaskDefinition.Launches(xml, Path.Combine("other", "itoguruma-viewer.exe")));
        Assert.False(StartupTaskDefinition.Launches(xml.Replace("--tray", "--other", StringComparison.Ordinal), ViewerPath));
        Assert.False(StartupTaskDefinition.Launches("<Task />", ViewerPath));
        Assert.False(StartupTaskDefinition.Launches("not xml", ViewerPath));
    }

    private static string? Value(XDocument task, string name) =>
        task.Descendants().Single(element => element.Name.LocalName == name).Value;
}
