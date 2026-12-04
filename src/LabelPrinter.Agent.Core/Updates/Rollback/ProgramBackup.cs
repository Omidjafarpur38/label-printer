using System.Security.Cryptography;
using System.Text.Json;

namespace LabelPrinter.Agent.Core.Updates;

public sealed record BackupFile(string Path, string Sha256, long Size);
public sealed record BackupManifest(int Schema, string Version, DateTimeOffset CreatedAt, IReadOnlyList<BackupFile> Files);

public sealed class BackupInvalidException(string message) : IOException(message);

/// <summary>
/// A verified copy of the installed program files (never the data directory) that the guard can restore. Every file is hashed when
/// copied and again before a restore, and a restore never starts from a backup that does not verify. The installer's own
/// uninstaller files (unins*) are neither backed up nor touched: they belong to the installer, not to the program.
/// </summary>
public static class ProgramBackup
{
    private const string ManifestName = "manifest.json";
    private const string FilesDir = "files";
    private const string TempSuffix = ".rollback-tmp";

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private static bool Excluded(string relative)
    {
        var name = System.IO.Path.GetFileName(relative);
        if (name.EndsWith(TempSuffix, StringComparison.OrdinalIgnoreCase)) return true;
        return !relative.Contains('/') && name.StartsWith("unins", StringComparison.OrdinalIgnoreCase);
    }

    private static string Rel(string root, string path) => System.IO.Path.GetRelativePath(root, path).Replace('\\', '/');

    private static IEnumerable<string> ProgramFiles(string appDir) =>
        Directory.EnumerateFiles(appDir, "*", SearchOption.AllDirectories).Where(f => !Excluded(Rel(appDir, f)));

    private static string HashFile(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(fs));
    }

    /// <summary>Bytes a backup of this folder needs (exact sum of the file sizes).</summary>
    public static long RequiredBytes(string appDir) => ProgramFiles(appDir).Sum(f => new FileInfo(f).Length);

    /// <summary>Copies and hashes every program file into <paramref name="backupDir"/>. The folder appears only when complete.</summary>
    public static BackupManifest Create(string appDir, string backupDir, string version, TimeProvider? clock = null)
    {
        if (!Directory.Exists(appDir)) throw new DirectoryNotFoundException(appDir);
        var tmp = backupDir + ".partial";
        if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        Directory.CreateDirectory(System.IO.Path.Combine(tmp, FilesDir));
        var files = new List<BackupFile>();
        foreach (var src in ProgramFiles(appDir))
        {
            var rel = Rel(appDir, src);
            var dest = System.IO.Path.Combine(tmp, FilesDir, rel.Replace('/', System.IO.Path.DirectorySeparatorChar));
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(dest)!);
            File.Copy(src, dest, overwrite: true);
            var hash = HashFile(dest);
            if (hash != HashFile(src)) throw new IOException("the file changed while it was being backed up: " + rel); // running program replaced under us
            files.Add(new BackupFile(rel, hash, new FileInfo(dest).Length));
        }
        var manifest = new BackupManifest(1, version, (clock ?? TimeProvider.System).GetUtcNow(), files.OrderBy(f => f.Path, StringComparer.Ordinal).ToList());
        File.WriteAllBytes(System.IO.Path.Combine(tmp, ManifestName), JsonSerializer.SerializeToUtf8Bytes(manifest, Json));
        if (Directory.Exists(backupDir)) Directory.Delete(backupDir, recursive: true);
        Directory.Move(tmp, backupDir);
        return manifest;
    }

    public static BackupManifest? ReadManifest(string backupDir)
    {
        try { return JsonSerializer.Deserialize<BackupManifest>(File.ReadAllBytes(System.IO.Path.Combine(backupDir, ManifestName)), Json); }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Problems found in the backup itself (empty = every file is present with its recorded hash).</summary>
    public static IReadOnlyList<string> Verify(string backupDir)
    {
        var problems = new List<string>();
        if (ReadManifest(backupDir) is not { Schema: 1 } m) return ["manifest missing or unreadable"];
        foreach (var f in m.Files)
        {
            var path = System.IO.Path.Combine(backupDir, FilesDir, f.Path.Replace('/', System.IO.Path.DirectorySeparatorChar));
            if (!File.Exists(path)) problems.Add("missing " + f.Path);
            else if (new FileInfo(path).Length != f.Size || HashFile(path) != f.Sha256) problems.Add("changed " + f.Path);
        }
        return problems;
    }

    /// <summary>How the program folder differs from the backup: missing, changed and extra files (empty = identical).</summary>
    public static IReadOnlyList<string> Diff(string appDir, BackupManifest manifest)
    {
        var diffs = new List<string>();
        var expected = manifest.Files.ToDictionary(f => f.Path, StringComparer.Ordinal);
        foreach (var f in manifest.Files)
        {
            var path = System.IO.Path.Combine(appDir, f.Path.Replace('/', System.IO.Path.DirectorySeparatorChar));
            if (!File.Exists(path)) diffs.Add("missing " + f.Path);
            else if (HashFile(path) != f.Sha256) diffs.Add("changed " + f.Path);
        }
        if (Directory.Exists(appDir))
            foreach (var path in ProgramFiles(appDir)) if (!expected.ContainsKey(Rel(appDir, path))) diffs.Add("extra " + Rel(appDir, path));
        return diffs;
    }

    /// <summary>
    /// Puts the backed-up program back: verifies the backup first, copies each file next to its target and moves it into place, retries
    /// files that are busy (a stopping process), removes files the failed version added, and finally proves the folder equals the backup.
    /// Throws <see cref="BackupInvalidException"/> before touching anything if the backup does not verify.
    /// </summary>
    public static void Restore(string backupDir, string appDir, int attempts, TimeSpan retryDelay, Action<TimeSpan>? sleep = null)
    {
        var problems = Verify(backupDir);
        if (problems.Count > 0) throw new BackupInvalidException("backup does not verify: " + string.Join("; ", problems.Take(5)));
        var manifest = ReadManifest(backupDir)!;
        sleep ??= Thread.Sleep;

        void Retry(Action action, string what)
        {
            for (var i = 1; ; i++)
            {
                try { action(); return; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (i >= attempts) throw new IOException($"could not {what}: {ex.Message}", ex);
                    sleep(retryDelay);
                }
            }
        }

        foreach (var f in manifest.Files)
        {
            var rel = f.Path.Replace('/', System.IO.Path.DirectorySeparatorChar);
            var src = System.IO.Path.Combine(backupDir, FilesDir, rel);
            var dest = System.IO.Path.Combine(appDir, rel);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(dest)!);
            var tmp = dest + TempSuffix;
            Retry(() => { File.Copy(src, tmp, overwrite: true); File.Move(tmp, dest, overwrite: true); }, "restore " + f.Path);
        }
        var keep = manifest.Files.Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
        foreach (var extra in ProgramFiles(appDir).Where(p => !keep.Contains(Rel(appDir, p))).ToList())
            Retry(() => File.Delete(extra), "remove " + Rel(appDir, extra));
        foreach (var dir in Directory.EnumerateDirectories(appDir, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length).ToList())
            if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);

        var after = Diff(appDir, manifest);
        if (after.Count > 0) throw new IOException("program folder still differs from the backup: " + string.Join("; ", after.Take(5)));
    }
}
