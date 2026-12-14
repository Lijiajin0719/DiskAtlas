using Microsoft.Win32;

namespace DiskAtlas.Infra;

/// <summary>Persists the data-directory pointer outside the data directory itself (config.json lives inside it).</summary>
public interface IDataDirStore
{
    string? Get(string name);

    void Set(string name, string? value);
}

/// <summary>HKCU\Software\DiskAtlas; survives deleting the old data directory.</summary>
public sealed class RegistryDataDirStore : IDataDirStore
{
    private const string SubKey = @"Software\DiskAtlas";

    public string? Get(string name)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(SubKey, false);
            return key?.GetValue(name) as string;
        }
        catch
        {
            return null;
        }
    }

    public void Set(string name, string? value)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(SubKey, true);
            if (key is null)
            {
                return;
            }

            if (string.IsNullOrEmpty(value))
            {
                key.DeleteValue(name, false);
            }
            else
            {
                key.SetValue(name, value, RegistryValueKind.String);
            }
        }
        catch
        {
        }
    }
}

public sealed class MemoryDataDirStore : IDataDirStore
{
    private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

    public string? Get(string name) => _values.TryGetValue(name, out string? value) ? value : null;

    public void Set(string name, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            _values.Remove(name);
        }
        else
        {
            _values[name] = value;
        }
    }
}
