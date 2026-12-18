using Xunit;

namespace NetworkAnalyzer.Tests;

/// <summary>A test that needs a Linux machine: elsewhere it is reported as SKIPPED (visible in the run), never as a pass that checked nothing.</summary>
public sealed class LinuxFactAttribute : FactAttribute
{
    public LinuxFactAttribute() { if (!OperatingSystem.IsLinux()) Skip = "needs Linux (/proc)"; }
}

/// <summary>A test that needs an interface the recorder would pick: up, Wi-Fi or Ethernet. Without one it is reported as SKIPPED.</summary>
public sealed class PhysicalInterfaceFactAttribute : FactAttribute
{
    public PhysicalInterfaceFactAttribute()
    {
        var any = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces().Any(n =>
            n.NetworkInterfaceType != System.Net.NetworkInformation.NetworkInterfaceType.Loopback && !SysInfo.IsFilterInstance(n.Name)
            && n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up && SysInfo.Kind(n.Name, n.Description, n.NetworkInterfaceType) is "wifi" or "ethernet");
        if (!any) Skip = "no up Wi-Fi or Ethernet interface on this machine";
    }
}

/// <summary>A test that runs a pure function of the page's script with Node: reported as SKIPPED when Node is not installed.</summary>
public sealed class NodeFactAttribute : FactAttribute
{
    public NodeFactAttribute()
    {
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("node", "--version") { RedirectStandardOutput = true, UseShellExecute = false });
            p!.WaitForExit(10000);
            if (p.ExitCode != 0) Skip = "node is not usable";
        }
        catch (Exception) { Skip = "node is not installed"; }
    }
}

/// <summary>A test that needs a file this account cannot read: not possible on Windows nor as root, where it is reported as SKIPPED.</summary>
public sealed class UnreadableFileFactAttribute : FactAttribute
{
    public UnreadableFileFactAttribute()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") Skip = "needs an account that cannot read a chmod 000 file (not Windows, not root)";
    }
}
