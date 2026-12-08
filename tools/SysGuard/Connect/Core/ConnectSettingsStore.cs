using Microsoft.Win32;

namespace SysGuard.Connect;

/// <summary>
/// Onde as preferências do Connect são gravadas. Existe para separar a regra (consentimento antes de
/// ligar) do registro do Windows: assim o teste cobre a regra em qualquer ambiente e o round-trip real
/// fica em um teste/selftest que sabe reconhecer HKCU somente leitura (sandbox).
/// </summary>
internal interface IConnectSettingsStore
{
    /// <summary>Descrição do destino, para log e diagnóstico (ex.: <c>HKCU\Software\SysGuard\Connect</c>).</summary>
    string Target { get; }

    /// <summary>True quando este ambiente consegue gravar (HKCU somente leitura devolve false).</summary>
    bool CanWrite { get; }

    int ReadInt(string name);

    bool WriteInt(string name, int value);

    bool DeleteKey();
}

/// <summary>Implementação real: HKCU, nunca HKLM (o agente do Connect não eleva).</summary>
internal sealed class RegistryConnectSettingsStore : IConnectSettingsStore
{
    private readonly string _keyPath;

    public RegistryConnectSettingsStore(string keyPath)
    {
        if (string.IsNullOrWhiteSpace(keyPath)) throw new ArgumentException("caminho vazio", nameof(keyPath));
        _keyPath = keyPath;
    }

    public string Target => @"HKCU\" + _keyPath;

    public string KeyPath => _keyPath;

    public bool CanWrite
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(_keyPath, writable: true);
                if (key is null) return false;
                key.SetValue("Probe", 1, RegistryValueKind.DWord);
                key.DeleteValue("Probe", throwOnMissingValue: false);
                return true;
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
                return false;
            }
        }
    }

    public int ReadInt(string name)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(_keyPath);
            return key?.GetValue(name) switch
            {
                int value => value,
                long value when value is >= int.MinValue and <= int.MaxValue => (int)value,
                string text when int.TryParse(text, out int parsed) => parsed,
                _ => 0,
            };
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return 0;
        }
    }

    public bool WriteInt(string name, int value)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(_keyPath, writable: true);
            if (key is null) return false;
            key.SetValue(name, value, RegistryValueKind.DWord);
            return true;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            ConnectLog.Warn("Connect: não foi possível gravar HKCU\\" + _keyPath + "\\" + name + ": " + ex.Message);
            return false;
        }
    }

    public bool DeleteKey()
    {
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(_keyPath, throwOnMissingSubKey: false);
            return true;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            ConnectLog.Warn("Connect: não foi possível apagar HKCU\\" + _keyPath + ": " + ex.Message);
            return false;
        }
    }
}

/// <summary>Armazenamento em memória para teste/selftest da regra, sem tocar no registro da máquina.</summary>
internal sealed class MemoryConnectSettingsStore : IConnectSettingsStore
{
    private readonly Dictionary<string, int> _values = new(StringComparer.Ordinal);

    public string Target => "memoria";

    public bool CanWrite => true;

    public IReadOnlyDictionary<string, int> Values => _values;

    public int ReadInt(string name) => _values.TryGetValue(name, out int value) ? value : 0;

    public bool WriteInt(string name, int value)
    {
        _values[name] = value;
        return true;
    }

    public bool DeleteKey()
    {
        _values.Clear();
        return true;
    }
}
