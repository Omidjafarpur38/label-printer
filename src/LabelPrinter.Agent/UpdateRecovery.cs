using LabelPrinter.Agent.Core.Updates;

namespace LabelPrinter.Agent;

/// <summary>
/// The step between "installer verified" and "installer started": nothing is replaced unless a verified backup of the running
/// version exists, a transaction records the attempt, and the guard (a copy of the OLD program) is already supervising. If any part
/// fails the update is refused and nothing has changed.
/// </summary>
internal static class UpdateRecovery
{
    public const long SafetyMarginBytes = 64L * 1024 * 1024;
    public static string GuardExeName => OperatingSystem.IsWindows() ? "LabelPrinterAgent.exe" : "LabelPrinterAgent";

    public static string BackupDir(string dataDir, string version) => Path.Combine(TransactionStore.Dir(dataDir), "backup-" + version);

    public static ActionResult Prepare(AgentHost host, IPlatform platform, FileLog log, UpdateOffer offer, string installerPath, UpdateOptions options, TimeProvider clock)
    {
        var appDir = Path.GetFullPath(options.AppDir ?? AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (TransactionStore.Load(host.DataDir) is { IsTerminal: false } open)
            return new(false, $"یک به‌روزرسانی دیگر (نسخه‌ی {open.ToVersion}) هنوز در جریان است؛ بعد از پایان آن دوباره تلاش کنید.");
        try
        {
            var need = ProgramBackup.RequiredBytes(appDir) + SafetyMarginBytes;
            var free = options.FreeBytes?.Invoke(host.DataDir) ?? new DriveInfo(Path.GetPathRoot(Path.GetFullPath(host.DataDir))!).AvailableFreeSpace;
            if (free < need)
            {
                log.Write($"update refused: {need / 1048576} MB needed for the backup, {free / 1048576} MB free");
                return new(false, "فضای خالی دیسک برای نسخه‌ی پشتیبان کافی نیست. بدون پشتیبان به‌روزرسانی انجام نمی‌شود؛ فضا آزاد کنید.");
            }
            host.EnsureDataDir();
            var backupDir = BackupDir(host.DataDir, options.CurrentVersion);
            var manifest = ProgramBackup.Create(appDir, backupDir, options.CurrentVersion, clock);
            if (ProgramBackup.Verify(backupDir).Count > 0 || manifest.Files.Count == 0) throw new IOException("backup did not verify");
            var guardExe = Path.Combine(backupDir, "files", GuardExeName);
            if (!File.Exists(guardExe)) throw new FileNotFoundException("the previous program is not in the backup", guardExe);

            var txn = new UpdateTransaction(Guid.NewGuid(), options.CurrentVersion, offer.Version, Path.GetFileNameWithoutExtension(installerPath), appDir, backupDir,
                AgentWasRunning: true, UpdateState.Staged, clock.GetUtcNow());
            if (!TransactionStore.TryCreate(host.DataDir, txn)) throw new IOException("another update is open");

            if (!platform.LaunchGuard(guardExe, "update-guard --data-dir \"" + host.DataDir + "\""))
            {
                Abandon(host, platform, backupDir, "GUARD_LAUNCH_FAILED", clock);
                return new(false, "نظارت‌گر بازگردانی راه نیفتاد؛ بدون آن به‌روزرسانی انجام نمی‌شود.");
            }
            try { platform.SetGuardRunOnce("\"" + guardExe + "\" update-guard --data-dir \"" + host.DataDir + "\""); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { log.Write("could not register the resume-after-reboot command: " + ex.GetType().Name); }
            log.Write($"update {txn.FromVersion} -> {txn.ToVersion}: backup of {manifest.Files.Count} files verified, guard started");
            return new(true, "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Write("update refused, backup failed: " + ex.GetType().Name + " " + ex.Message);
            return new(false, "نسخه‌ی پشتیبان ساخته نشد؛ بدون آن به‌روزرسانی انجام نمی‌شود.");
        }
    }

    /// <summary>The installer could not be started after all: the attempt is closed and its backup removed.</summary>
    public static void Abandon(AgentHost host, IPlatform platform, string backupDir, string reason, TimeProvider clock)
    {
        TransactionStore.Transition(host.DataDir, UpdateState.Abandoned, reason, clock: clock);
        try { platform.SetGuardRunOnce(null); } catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
        try { if (Directory.Exists(backupDir)) Directory.Delete(backupDir, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
