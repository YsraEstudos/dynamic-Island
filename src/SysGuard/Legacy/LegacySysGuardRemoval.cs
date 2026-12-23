using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace SysGuard;

/// <summary>
/// Apaga o que o antigo bloqueador do SysGuard deixou na máquina: os dois serviços, o bloco no arquivo hosts,
/// o DNS do filtro, as políticas de navegador, a pasta em ProgramData e a chave Run (HKLM). O app não bloqueia
/// mais nada na rede; isto só existe para instalações antigas. Precisa de administrador.
/// </summary>
internal static class LegacySysGuardRemoval
{
    public const string HostsBeginMarker = "# >>> SysGuard protection (managed automatically) >>>";
    public const string HostsEndMarker = "# <<< SysGuard protection <<<";

    // O vigia vem primeiro: vivo, ele religaria o serviço principal.
    private static readonly string[] Services = ["SysGuardWatchdogSvc", "SysGuardSvc"];

    private const string RunKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "SysGuard";
    private const string Chrome = @"SOFTWARE\Policies\Google\Chrome";
    private const string Edge = @"SOFTWARE\Policies\Microsoft\Edge";

    /// <summary>Resolvedores CleanBrowsing que o bloqueador configurava (Adult e o antigo Family).</summary>
    private static readonly IPAddress[] FilterResolvers = new[]
    {
        "185.228.168.10", "185.228.169.11", "2a0d:2a00:1::1", "2a0d:2a00:2::1",
        "185.228.168.168", "185.228.169.168", "2a0d:2a00:1::", "2a0d:2a00:2::",
    }.Select(IPAddress.Parse).ToArray();

    /// <summary>Exatamente os valores que o bloqueador gravava; um valor diferente não é nosso e fica.</summary>
    private static readonly (string Key, string Name, object Value)[] Policies =
    [
        (Chrome, "DnsOverHttpsMode", "off"),
        (Chrome, "ForceGoogleSafeSearch", 1),
        (Chrome, "IncognitoModeAvailability", 1),
        (Chrome, "BrowserGuestModeEnabled", 0),
        (Chrome, "BrowserAddPersonEnabled", 0),
        (Edge, "DnsOverHttpsMode", "off"),
        (Edge, "ForceBingSafeSearch", 2),
        (Edge, "ForceGoogleSafeSearch", 1),
        (Edge, "InPrivateModeAvailability", 1),
        (Edge, "BrowserGuestModeEnabled", 0),
        (Edge, "BrowserAddPersonEnabled", 0),
        (Edge + @"\URLBlocklist", "1", "edge://extensions"),
        (Edge + @"\URLBlocklist", "2", "chrome://extensions"),
        (@"SOFTWARE\Policies\Mozilla\Firefox\DNSOverHTTPS", "Enabled", 0),
        (@"SOFTWARE\Policies\Mozilla\Firefox\DNSOverHTTPS", "Locked", 1),
        (@"SOFTWARE\Policies\BraveSoftware\Brave", "DnsOverHttpsMode", "off"),
        (@"SOFTWARE\Policies\Chromium", "DnsOverHttpsMode", "off"),
        (@"SOFTWARE\Policies\Vivaldi", "DnsOverHttpsMode", "off"),
    ];

    private static string DataDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), AppInfo.AppName);

    private static string HostsPath => Path.Combine(Environment.SystemDirectory, "drivers", "etc", "hosts");

    /// <summary>True quando sobrou algo do bloqueador. Só lê, funciona sem administrador.</summary>
    public static bool IsPresent()
    {
        try
        {
            return Services.Any(IsServiceRegistered)
                || HasLegacyAutostart()
                || File.Exists(Path.Combine(DataDirectory, "DynamicIsland.exe"))
                || (File.Exists(HostsPath) && File.ReadAllText(HostsPath).Contains(HostsBeginMarker, StringComparison.Ordinal));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Log.Error("Limpeza do SysGuard: não foi possível verificar a instalação antiga.", ex);
            return false;
        }
    }

    /// <summary>
    /// True quando é a chave Run antiga (HKLM) que abre a ilha no logon: antes de apagá-la, a ilha precisa
    /// registrar o próprio início automático.
    /// </summary>
    public static bool HasLegacyAutostart()
    {
        using var key = Registry.LocalMachine.OpenSubKey(RunKeyPath);
        return key?.GetValue(RunValueName) is not null;
    }

    /// <summary>Roda a limpeza em um processo elevado (UAC) e devolve o código de saída.</summary>
    public static int RunElevated()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = Environment.ProcessPath!,
                Arguments = "--remove-sysguard",
                UseShellExecute = true,
                Verb = "runas",
            });
            if (process is null) return 1;
            process.WaitForExit();
            return process.ExitCode;
        }
        catch (Win32Exception ex)
        {
            Log.Error("Limpeza do SysGuard: elevação recusada ou indisponível.", ex);
            return 1;
        }
    }

    /// <summary>Modo <c>--remove-sysguard</c>. 0 quando não sobrou nenhum bloqueio.</summary>
    public static int Run()
    {
        using (var identity = WindowsIdentity.GetCurrent())
        {
            if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                return RunElevated();
        }

        Log.Info("Limpeza do SysGuard: iniciando.");
        TryStep("travar o vigia", () =>
        {
            if (Directory.Exists(DataDirectory))
                File.WriteAllText(Path.Combine(DataDirectory, "install.lock"), DateTimeOffset.UtcNow.ToString("O"));
        });
        foreach (string service in Services) Sc("stop " + service);
        foreach (string service in Services) Sc("delete " + service);
        TryStep("encerrar os processos antigos", KillOldProcesses);

        // Só depois dos serviços mortos, senão eles regravariam o que for apagado.
        bool hosts = TryStep("limpar o hosts", CleanHosts);
        bool dns = TryStep("restaurar o DNS", RestoreDns);
        bool policies = TryStep("remover as políticas", RemovePolicies);

        TryStep("remover o início automático antigo", () =>
        {
            using var key = Registry.LocalMachine.OpenSubKey(RunKeyPath, writable: true);
            key?.DeleteValue(RunValueName, throwOnMissingValue: false);
        });

        // O estado salvo (DNS original) só é descartado quando a restauração deu certo.
        if (hosts && dns && policies)
            TryStep("apagar a pasta antiga", () => Directory.Delete(DataDirectory, recursive: true));

        bool ok = hosts && dns && policies && !Services.Any(IsServiceRegistered);
        Log.Info("Limpeza do SysGuard: " + (ok ? "concluída." : "incompleta; será tentada de novo."));
        return ok ? 0 : 1;
    }

    /// <summary>Puro: tira o bloco gerenciado do hosts, preservando o resto como está.</summary>
    internal static string StripHostsSection(string content)
    {
        int begin = content.IndexOf(HostsBeginMarker, StringComparison.Ordinal);
        if (begin < 0) return content;
        int end = content.IndexOf(HostsEndMarker, begin, StringComparison.Ordinal);
        // Bloco sem fim: apagar "daqui para baixo" poderia levar entradas do usuário.
        if (end < 0) throw new InvalidDataException("O hosts contém um bloco de proteção incompleto.");
        int after = content.IndexOf('\n', end);
        return content[..begin] + (after < 0 ? string.Empty : content[(after + 1)..]);
    }

    private static void CleanHosts()
    {
        if (!File.Exists(HostsPath)) return;
        // Latin1 devolve os mesmos bytes na volta, qualquer que seja a codificação do arquivo.
        string content = File.ReadAllText(HostsPath, Encoding.Latin1);
        string cleaned = StripHostsSection(content);
        if (cleaned == content) return;

        var attributes = File.GetAttributes(HostsPath);
        File.SetAttributes(HostsPath, FileAttributes.Normal);
        try
        {
            // Antivírus costuma segurar o hosts por instantes.
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    File.WriteAllText(HostsPath, cleaned, Encoding.Latin1);
                    break;
                }
                catch (Exception ex) when (attempt < 6 && ex is IOException or UnauthorizedAccessException)
                {
                    Thread.Sleep(500 * attempt);
                }
            }
        }
        finally
        {
            File.SetAttributes(HostsPath, attributes);
        }

        RunTool("ipconfig.exe", "/flushdns");
    }

    /// <summary>Só mexe em adaptador que ainda aponta para o filtro; volta ao DNS salvo ou ao DHCP.</summary>
    private static void RestoreDns()
    {
        string statePath = Path.Combine(DataDirectory, "state", "dns.dat");
        string[] saved = File.Exists(statePath) ? File.ReadAllLines(statePath) : [];
        bool failed = false;

        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            var effective = adapter.GetIPProperties().DnsAddresses;
            foreach (var (family, addressFamily) in new[]
                     {
                         ("ipv4", System.Net.Sockets.AddressFamily.InterNetwork),
                         ("ipv6", System.Net.Sockets.AddressFamily.InterNetworkV6),
                     })
            {
                if (!effective.Any(a => a.AddressFamily == addressFamily && IsFilterResolver(a))) continue;

                string target = $"name=\"{adapter.Name}\"";
                string[] servers = OriginalServers(saved, adapter.Id, family);
                if (servers.Length == 0)
                {
                    failed |= RunTool("netsh.exe", $"interface {family} set dnsservers {target} source=dhcp") != 0;
                    continue;
                }

                failed |= RunTool("netsh.exe",
                    $"interface {family} set dnsservers {target} source=static address={servers[0]} register=primary validate=no") != 0;
                for (int i = 1; i < servers.Length; i++)
                    failed |= RunTool("netsh.exe",
                        $"interface {family} add dnsservers {target} address={servers[i]} index={i + 1} validate=no") != 0;
            }
        }

        if (failed) throw new IOException("O netsh não confirmou a restauração do DNS.");
    }

    internal static bool IsFilterResolver(IPAddress address) =>
        FilterResolvers.Contains(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);

    /// <summary>Puro: servidores estáticos originais em dns.dat (id, nome, família, estático, lista).</summary>
    internal static string[] OriginalServers(IEnumerable<string> lines, string adapterId, string family)
    {
        foreach (string line in lines)
        {
            var parts = line.Split('\t');
            if (parts.Length != 5 || parts[2] != family
                || !string.Equals(parts[0], adapterId, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!bool.TryParse(parts[3], out bool hadStatic) || !hadStatic) return [];
            return parts[4].Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Where(s => IPAddress.TryParse(s, out var address) && !IsFilterResolver(address))
                .ToArray();
        }

        return [];
    }

    private static void RemovePolicies()
    {
        foreach (var (path, name, value) in Policies)
        {
            using var key = Registry.LocalMachine.OpenSubKey(path, writable: true);
            if (value.Equals(key?.GetValue(name))) key!.DeleteValue(name, throwOnMissingValue: false);
        }
    }

    private static void KillOldProcesses()
    {
        string prefix = DataDirectory + Path.DirectorySeparatorChar;
        foreach (var process in Process.GetProcessesByName("DynamicIsland"))
        {
            using (process)
            {
                try
                {
                    if (process.MainModule?.FileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) != true) continue;
                    process.Kill();
                    process.WaitForExit(10_000);
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
                {
                    Log.Error("Limpeza do SysGuard: processo antigo não encerrado.", ex);
                }
            }
        }
    }

    private static bool IsServiceRegistered(string name)
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{name}");
        // DeleteFlag = já apagado, some do SCM quando o último identificador fechar.
        return key is not null && key.GetValue("DeleteFlag") is null;
    }

    private static void Sc(string arguments) => RunTool("sc.exe", arguments);

    private static int RunTool(string tool, string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, tool),
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
        });
        if (process is null) return -1;
        if (!process.WaitForExit(30_000))
        {
            process.Kill();
            return -1;
        }

        Log.Info($"{tool} {arguments}: código {process.ExitCode}.");
        // "sc stop" volta antes de o serviço parar.
        if (tool == "sc.exe" && arguments.StartsWith("stop ", StringComparison.Ordinal)) Thread.Sleep(3000);
        return process.ExitCode;
    }

    private static bool TryStep(string what, Action step)
    {
        try
        {
            step();
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("Limpeza do SysGuard: falha ao " + what + ".", ex);
            return false;
        }
    }
}
