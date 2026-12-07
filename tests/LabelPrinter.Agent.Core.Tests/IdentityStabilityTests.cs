using LabelPrinter.Agent.Core.Tests.Harness;
using LabelPrinter.Agent.Core.Updates;

namespace LabelPrinter.Agent.Core.Tests;

/// <summary>
/// Pins the identifiers that must NOT change with the display rename (Label Printer Agent -> Flow Print / فلو پرینت).
/// Changing any of them would create a parallel installation, orphan the journal or credential, or strand the
/// auto-updater. docs/flow-print/migration.md lists each one with the reason. These are source-level checks, not a
/// test of a real pre-rename installer (none is available).
/// </summary>
public sealed class IdentityStabilityTests
{
    private static string Root()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "LabelPrinter.slnx"))) dir = Path.GetDirectoryName(dir);
        return dir ?? throw new SkipException("repository root not found");
    }

    private static string Read(string relative) => File.ReadAllText(Path.Combine(Root(), relative.Replace('/', Path.DirectorySeparatorChar)));

    [Test] public void InstallerUpgradeIdentityAndLocationsAreUnchanged()
    {
        var iss = Read("installer/LabelPrinterAgent.iss");
        Check.True(iss.Contains("AppId={{6C0B3A6E-5B7D-4B43-9D1F-0E3A7C2D9A51}"), "AppId (Windows upgrade identity) must stay");
        Check.True(iss.Contains(@"DefaultDirName={localappdata}\Programs\LabelPrinterAgent"), "install directory must stay");
        Check.True(iss.Contains(@"{localappdata}\Programs\LabelPrinterAgent\LabelPrinterAgent.exe"), "fresh-install detection path must stay");
        Check.True(iss.Contains("DataSubDir = 'LabelPrinterAgent'"), "data directory must stay");
        Check.True(iss.Contains("RunValue = 'LabelPrinterAgent'") && iss.Contains("ValueName: \"LabelPrinterAgent\""), "autostart (HKCU Run) value name must stay");
        Check.True(iss.Contains("OutputBaseFilename=LabelPrinterAgent-{#AppVersion}-win-x64-unsigned-setup"), "installer file name is validated by the signed manifest and by the ERP publish workflow");
        Check.True(iss.Contains("PrivilegesRequired=lowest"), "per-user install");
    }

    [Test] public void DisplayNamesAreTheNewProductName()
    {
        var iss = Read("installer/LabelPrinterAgent.iss");
        Check.True(iss.Contains("AppName=Flow Print\n") || iss.Contains("AppName=Flow Print\r"), "Add/Remove Programs name");
        Check.True(iss.Contains("UninstallDisplayName=Flow Print {#AppVersion}"), "uninstall display name");
        Check.True(!iss.Contains("Name: \"{autoprograms}\\Label Printer Agent") || iss.Contains("[InstallDelete]"), "old shortcut names appear only in the cleanup section");
        Check.True(iss.Contains("Name: \"{autoprograms}\\Label Printer Agent (experimental)\"") && iss.Contains("[InstallDelete]"), "old Start-menu folder is removed on upgrade");
        var html = Read("src/LabelPrinter.Agent/Ui/index.html");
        Check.True(html.Contains("فلو پرینت") && html.Contains("Flow Print"), "control window shows both names");
    }

    [Test] public void RuntimeIdentifiersAreUnchanged()
    {
        var host = Read("src/LabelPrinter.Agent/AgentHost.cs");
        Check.True(host.Contains("ProductName = \"LabelPrinterAgent\""), "data directory name");
        Check.True(host.Contains("Local\\\\LabelPrinterAgent.Instance.") && host.Contains("Local\\\\LabelPrinterAgent.Stop."), "single-instance mutex and stop event: a renamed one would allow a parallel agent during upgrade");
        Check.True(Read("src/LabelPrinter.Agent/Windows/Native.cs").Contains("\"LabelPrinterAgent/credential/v1\"u8"), "DPAPI entropy: changing it makes the stored credential unreadable and forces re-pairing");
        Check.Equal("LabelPrinterAgent-0.3.0-exp.1-win-x64-unsigned-setup.exe", UpdateManifest.InstallerFileName("0.3.0-exp.1"), "update installer name");
        Check.Equal("flowprinter", FlowRelease.Product, "release-contract product id (not a display name)");
    }

    [Test] public void NoPreRenameDisplayNameRemainsInShippedUserText()
    {
        foreach (var f in new[] { "src/LabelPrinter.Agent/Ui/index.html", "src/LabelPrinter.Agent/Ui/app.js", "src/LabelPrinter.Agent/Ui/manifest.webmanifest", "docs/installer-notice.txt", "docs/setup-guide.md", "docs/privacy.md" })
        {
            var t = Read(f);
            Check.True(!t.Contains("Label Printer Agent") && !t.Contains("عامل چاپ لیبل"), f + " still shows the old product name");
        }
    }
}
