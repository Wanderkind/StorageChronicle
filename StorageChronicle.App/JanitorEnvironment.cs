using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using StorageChronicle.Core;

namespace StorageChronicle.App;

/// <summary>
/// Where DiskJanitor registration, settings, run records and transfer folders live. Normally this
/// is the current user's registry key and %LOCALAPPDATA%. When STORAGECHRONICLE_JANITOR_SANDBOX
/// names a test folder, every value and path moves into that folder instead, so UI tests never
/// read or write HKCU, the installed engine or the live configuration. Setting STORAGECHRONICLE_DB
/// alone does not isolate DiskJanitor.
/// </summary>
internal sealed class JanitorEnvironment
{
    internal const string SandboxVariable = "STORAGECHRONICLE_JANITOR_SANDBOX";
    private const string RegistryKey = @"Software\StorageChronicle\DiskJanitor";
    private readonly object _gate = new();
    private readonly string? _registryFile;

    private static readonly Lazy<JanitorEnvironment> Instance = new(Create);
    public static JanitorEnvironment Current => Instance.Value;

    public string? SandboxRoot { get; }
    public bool IsSandbox => SandboxRoot is not null;
    public string LocalApplicationData { get; }

    /// <summary>Per-user DiskJanitor configuration: priorities, D: plan, run records, issued plans.</summary>
    public string ConfigurationDirectory { get; }

    private JanitorEnvironment(string? sandbox, string localData)
    {
        SandboxRoot = sandbox;
        LocalApplicationData = localData;
        if (sandbox is null)
            ConfigurationDirectory = DiskJanitorPaths.Resolve(localData);
        else
        {
            ConfigurationDirectory = Path.Combine(sandbox, "config");
            _registryFile = Path.Combine(sandbox, "registry.json");
        }
    }

    private static JanitorEnvironment Create()
    {
        string localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string? sandbox = Environment.GetEnvironmentVariable(SandboxVariable);
        if (string.IsNullOrWhiteSpace(sandbox))
            return new(null, localData);

        sandbox = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sandbox));
        if (!Directory.Exists(sandbox))
            throw new DirectoryNotFoundException("The DiskJanitor test sandbox does not exist.");
        string live = DiskJanitorPaths.Resolve(localData);
        var registered = Registry.GetValue(@"HKEY_CURRENT_USER\" + RegistryKey, "InstallDirectory", null) as string;
        foreach (string? protectedPath in new[] { live, registered })
        {
            if (protectedPath is null) continue;
            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(protectedPath));
            if (Overlaps(full, sandbox))
                throw new InvalidOperationException("The DiskJanitor test sandbox overlaps the live configuration or installed engine.");
        }
        return new(sandbox, localData);
    }

    private static bool Overlaps(string a, string b) =>
        a.Equals(b, StringComparison.OrdinalIgnoreCase) ||
        a.StartsWith(b + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
        b.StartsWith(a + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    public object? GetValue(string name)
    {
        if (_registryFile is null)
            return Registry.GetValue(@"HKEY_CURRENT_USER\" + RegistryKey, name, null);
        lock (_gate)
        {
            var values = ReadSandboxValues();
            if (values[name] is not JsonObject value)
                return null;
            return value["kind"]?.GetValue<string>() switch
            {
                "String" => value["value"]?.GetValue<string>(),
                "DWord" => value["value"]?.GetValue<int>(),
                "QWord" => value["value"]?.GetValue<long>(),
                _ => null
            };
        }
    }

    /// <summary>A read-only copy of the named values, for migration adapters and backups.</summary>
    public Dictionary<string, object?> Snapshot(IEnumerable<string> names) =>
        names.Distinct(StringComparer.Ordinal).ToDictionary(name => name, GetValue, StringComparer.Ordinal);

    public void SetValue(string name, object value, RegistryValueKind kind)
    {
        if (_registryFile is null)
        {
            Registry.SetValue(@"HKEY_CURRENT_USER\" + RegistryKey, name, value, kind);
            return;
        }
        lock (_gate)
        {
            var values = ReadSandboxValues();
            values[name] = new JsonObject
            {
                ["kind"] = kind.ToString(),
                ["value"] = kind switch
                {
                    RegistryValueKind.String => JsonValue.Create((string)value),
                    RegistryValueKind.DWord => JsonValue.Create(Convert.ToInt32(value)),
                    RegistryValueKind.QWord => JsonValue.Create(Convert.ToInt64(value)),
                    _ => throw new ArgumentException("Unsupported sandbox value kind.")
                }
            };
            string temporary = _registryFile + ".tmp";
            File.WriteAllText(temporary, values.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, _registryFile, overwrite: true);
        }
    }

    /// <summary>Removes one value. A missing value is not an error.</summary>
    public void DeleteValue(string name)
    {
        if (_registryFile is null)
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryKey, writable: true);
            key?.DeleteValue(name, throwOnMissingValue: false);
            return;
        }
        lock (_gate)
        {
            var values = ReadSandboxValues();
            if (!values.Remove(name))
                return;
            string temporary = _registryFile + ".tmp";
            File.WriteAllText(temporary, values.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, _registryFile, overwrite: true);
        }
    }

    /// <summary>
    /// Serializes short per-drive schedule saves, claims and commits across processes without holding
    /// the long-running cleanup execution mutex or blocking the UI for an active cleanup run.
    /// </summary>
    public T WithSettingsLock<T>(Func<T> action)
    {
        string mutexName;
        if (IsSandbox)
        {
            byte[] hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(SandboxRoot!.ToUpperInvariant()));
            mutexName = @"Local\DiskJanitor-Settings-" + Convert.ToHexStringLower(hash)[..16];
        }
        else
        {
            string sid = WindowsIdentity.GetCurrent().User?.Value
                ?? throw new InvalidOperationException("Cannot resolve the current Windows user for settings synchronization.");
            mutexName = @"Global\DiskJanitor-Settings-" + sid;
        }
        using var mutex = new Mutex(false, mutexName);
        bool entered = false;
        try
        {
            try { entered = mutex.WaitOne(TimeSpan.FromSeconds(5)); }
            catch (AbandonedMutexException) { entered = true; }
            if (!entered)
                throw new IOException("Another schedule update is in progress. Try saving again.");
            return action();
        }
        finally
        {
            if (entered) mutex.ReleaseMutex();
        }
    }

    public void WithSettingsLock(Action action) => WithSettingsLock(() => { action(); return true; });

    private JsonObject ReadSandboxValues() =>
        File.Exists(_registryFile) ? JsonNode.Parse(File.ReadAllText(_registryFile!)) as JsonObject ?? [] : [];

    /// <summary>The registered engine folder, validated as a local fixed directory.</summary>
    public string ResolveInstallDirectory()
    {
        var registered = GetValue("InstallDirectory") as string;
        if (IsSandbox && registered is null)
            throw new IOException("The test sandbox has no registered engine.");
        return DiskJanitorPaths.Resolve(LocalApplicationData, registered);
    }

    /// <summary>
    /// Creates a new private folder, readable only by the current user, for passing one plan and
    /// request to the engine. Paths are never passed on the command line.
    /// </summary>
    public string CreateTransferDirectory()
    {
        string parent = IsSandbox
            ? Path.Combine(SandboxRoot!, "transfer")
            : Path.Combine(LocalApplicationData, "StorageChronicle", "cleanup-transfer");
        Directory.CreateDirectory(parent);
        foreach (var stale in new DirectoryInfo(parent).EnumerateDirectories())
        {
            if (stale.CreationTimeUtc < DateTime.UtcNow.AddDays(-1) && (stale.Attributes & FileAttributes.ReparsePoint) == 0)
            {
                try { stale.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
        string path = Path.Combine(parent, Guid.NewGuid().ToString("N"));
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var user = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("Cannot resolve the current user.");
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).Create(security);
        return path;
    }

    public static void DeleteTransferDirectory(string? path)
    {
        if (path is null) return;
        try
        {
            var directory = new DirectoryInfo(path);
            if (directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) == 0)
                directory.Delete(recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
