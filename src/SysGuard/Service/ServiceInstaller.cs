using System.Diagnostics;
using System.Text;
using Microsoft.Win32;

namespace SysGuard;

internal sealed record InstallOutcome(bool Success, string? Error)
{
    public static InstallOutcome Ok() => new(true, null);
    public static InstallOutcome Fail(string error) => new(false, error);
}

/// <summary>
/// Instalação, reparo e limpeza da desinstalação. Roda com privilégios de administrador
/// (janela de setup elevada); o serviço em si usa apenas a parte de limpeza agendada.
/// </summary>
internal static class ServiceInstaller
{
    private static readonly ICommandRunner Runner = new ProcessCommandRunner();
    // Uma versão anterior pode gastar até dois minutos restaurando o hosts antes das chamadas de DNS.
    private static readonly TimeSpan MainServiceStopTimeout = TimeSpan.FromMinutes(4);

    public static bool IsInstalled => ScService.IsInstalled();

    public static bool IsRunning => ScService.IsRunning(Runner);

    /// <summary>
    /// Instala (senha nova) ou repara (senha nula = mantém a existente) a proteção.
    /// </summary>
    public static InstallOutcome Install(string sourceExePath, string? newPassword)
    {
        SystemState? state = null;
        string? previousExe = null;
        // Só vira true quando os arquivos começam a ser substituídos. Antes disso, uma falha
        // (ex.: o serviço anterior não parou) não modificou nada — o rollback não pode desfazer
        // uma instalação que nunca começou (foi assim que um reparo abortado apagou serviços
        // e a proteção de uma instalação saudável em 2026-12-10).
        bool arquivosSubstituidos = false;
        bool wasInstalled = ScService.IsInstalled();
        bool watchdogWasInstalled = ScService.IsInstalled(AppInfo.WatchdogServiceName);
        InstallOutcome Fail(string error)
        {
            Log.Error("Instalação: " + error);
            Rollback(state, wasInstalled, previousExe, watchdogWasInstalled, arquivosSubstituidos);
            TryDeleteFile(AppInfo.InstallLockPath);
            return InstallOutcome.Fail(error);
        }

        try
        {
            Log.Info($"Instalação: iniciando (reparo={wasInstalled}).");

            // Marcador de desinstalação antiga não pode auto-desinstalar uma instalação nova.
            TryDeleteFile(AppInfo.PendingDeletePath);
            // Enquanto o reparo para os serviços, o vigia não pode religar um ao outro.
            WriteInstallLock();

            if (wasInstalled && !StopExistingService())
                return Fail("O serviço anterior não parou; a instalação foi abortada para não substituir um exe em uso.");

            if (PrepareTrustedDirectories(fresh: !wasInstalled) is { } directoryError) return Fail(directoryError);
            if (CopyExecutable(sourceExePath, out previousExe) is { } copyError) return Fail(copyError);
            arquivosSubstituidos = true;
            if (CopyCompanions(sourceExePath) is { } companionsError) return Fail(companionsError);
            if (!ApplyAcls()) return Fail("Não foi possível proteger as permissões da pasta de instalação.");

            state = SystemState.CreateDefault();
            if (!HasCompleteState())
            {
                if (state.IsHostsProtected() || File.Exists(AppInfo.HostsBackupPath)
                    || File.Exists(AppInfo.PoliciesStatePath) || File.Exists(AppInfo.DnsStatePath))
                {
                    state.EmergencyReset();
                }

                state.Snapshot();
                if (!HasCompleteState())
                    return Fail("Não foi possível guardar o estado original do sistema (hosts/DNS/políticas).");
            }

            if (newPassword is not null)
            {
                if (!PasswordHasher.IsAcceptable(newPassword, out var passwordError))
                    return Fail(passwordError ?? "Senha inválida.");
                PasswordConfig.Create(AppInfo.ConfigPath, newPassword);
            }

            if (!File.Exists(AppInfo.ConfigPath))
                return Fail("Nenhuma senha definida. Execute a instalação com uma senha nova.");

            File.WriteAllText(
                AppInfo.InstallStatePath,
                $"version={AppInfo.Version}\ninstalled={DateTimeOffset.Now:O}\n",
                new UTF8Encoding(false));

            var create = ScService.Create(Runner, AppInfo.InstalledExePath);
            if (!create.Success)
                return Fail("Não foi possível criar o serviço: " + create.Output);

            if (!ScService.EnsureImagePath(AppInfo.InstalledExePath, out var imagePathError))
                return Fail("Não foi possível ajustar o caminho do serviço: " + imagePathError);

            var recovery = ScService.ConfigureRecovery(Runner);
            if (!recovery.Success)
                Log.Error("Instalação: não foi possível configurar a recuperação do serviço: " + recovery.Output);
            ScService.SetDescription(Runner);

            // Serviço gêmeo: reinicia o principal quando ele para; o principal também vigia este.
            var createWatchdog = ScService.CreateWatchdog(Runner, AppInfo.InstalledExePath);
            if (!createWatchdog.Success)
                return Fail("Não foi possível criar o serviço vigia: " + createWatchdog.Output);

            if (!ScService.EnsureWatchdogImagePath(AppInfo.InstalledExePath, out var watchdogImageError))
                return Fail("Não foi possível ajustar o caminho do serviço vigia: " + watchdogImageError);

            var watchdogRecovery = ScService.ConfigureRecovery(Runner, AppInfo.WatchdogServiceName);
            if (!watchdogRecovery.Success)
                Log.Error("Instalação: recuperação do serviço vigia: " + watchdogRecovery.Output);
            ScService.SetWatchdogDescription(Runner);

            var start = ScService.Start(Runner);
            if (!ScService.WaitForState(Runner, running: true, TimeSpan.FromSeconds(25)))
                return Fail("O serviço não iniciou: " + start.Output);

            if (!WaitForPipe(TimeSpan.FromSeconds(20)))
                return Fail("O serviço iniciou, mas não respondeu ao controle. Diagnóstico em %TEMP%\\SysGuard.log e %TEMP%\\SysGuard-service.log.");

            var activationTimeout = TimeSpan.FromMilliseconds(PipeClient.ProtectionOperationTimeoutMs);
            if (!WaitForHealthy(activationTimeout, out var healthStatus))
                return Fail("O serviço iniciou, mas não confirmou as camadas de bloqueio. Último STATUS: "
                            + healthStatus + ". Detalhes em %TEMP%\\SysGuard-service.log.");

            var watchStart = ScService.Start(Runner, AppInfo.WatchdogServiceName);
            if (!ScService.WaitForState(Runner, running: true, TimeSpan.FromSeconds(20), AppInfo.WatchdogServiceName))
                return Fail("O serviço vigia não iniciou: " + watchStart.Output);

            WriteRunKey();
            // Carimba o componente somente após confirmar o serviço principal e o vigia.
            File.WriteAllText(AppInfo.ComponentPath, AppInfo.ComponentVersion + "\n", new UTF8Encoding(false));
            // O exe antigo fica em .old até aqui: se algo falhasse antes, o rollback ainda podia
            // restaurá-lo. Só agora ele sai do caminho (ou fica agendado para o próximo boot).
            RetirePrevious(previousExe, allowDeleteOnReboot: true);
            TryDeleteFile(AppInfo.InstallLockPath);
            Log.Info("Instalação: concluída (serviço principal + vigia).");
            return InstallOutcome.Ok();
        }
        catch (Exception ex)
        {
            Log.Error("Instalação falhou.", ex);
            Rollback(state, wasInstalled, previousExe, watchdogWasInstalled, arquivosSubstituidos);
            TryDeleteFile(AppInfo.InstallLockPath);
            return InstallOutcome.Fail(ex.Message);
        }
    }

    /// <summary>Remove a proteção e os dois serviços mesmo sem o serviço responder (via setup elevado).</summary>
    public static InstallOutcome ForceUninstall()
    {
        try
        {
            Log.Info("Desinstalação forçada: iniciando.");
            WriteInstallLock();
            // O vigia para primeiro: se ficasse vivo, reiniciaria o principal no meio da remoção.
            StopExistingService();

            var delete = ScService.Delete(Runner);
            var deleteWatchdog = ScService.Delete(Runner, AppInfo.WatchdogServiceName);
            bool servicesGone = !ScService.IsInstalled() && !ScService.IsInstalled(AppInfo.WatchdogServiceName);
            if (!servicesGone)
            {
                Log.Error("Desinstalação forçada: serviço ainda registrado: " + delete.Output + " / " + deleteWatchdog.Output);
                return InstallOutcome.Fail(
                    "Os serviços não puderam ser removidos agora. Reinicie o computador e execute a remoção forçada de novo.");
            }

            // sc delete marca remoção, mas o processo pode continuar rodando até parar/reiniciar.
            if (PipeClient.Send("PING", 1500) == "OK")
            {
                Log.Error("Desinstalação forçada: o processo do serviço ainda está em execução.");
                return InstallOutcome.Fail(
                    "O serviço ainda está em execução. Reinicie o computador e execute a remoção forçada de novo.");
            }

            DeleteRunKey();
            SystemState.CreateDefault().EmergencyReset();
            if (!TryDeleteDirectory(AppInfo.ProgramDataDirectory))
                Log.Info("Desinstalação forçada: a pasta será removida em um próximo boot.");

            return InstallOutcome.Ok();
        }
        catch (Exception ex)
        {
            Log.Error("Desinstalação forçada falhou.", ex);
            return InstallOutcome.Fail(ex.Message);
        }
        finally
        {
            TryDeleteFile(AppInfo.InstallLockPath);
        }
    }

    /// <summary>
    /// Agenda a limpeza que para e apaga o serviço e a pasta após a resposta OK da bandeja.
    /// Devolve false se nem o PowerShell pôde ser iniciado (o marcador fica para o próximo boot).
    /// </summary>
    public static bool SpawnUninstallCleanup(ICommandRunner runner)
    {
        try
        {
            var scriptPath = Path.Combine(Path.GetTempPath(), "SysGuard-cleanup.ps1");
            var programData = AppInfo.ProgramDataDirectory.Replace("'", "''");
            var script = $$"""
                $ErrorActionPreference = 'SilentlyContinue'
                Start-Sleep -Seconds 3
                $sc = Join-Path $env:SystemRoot 'System32\sc.exe'
                & $sc stop {{AppInfo.WatchdogServiceName}} | Out-Null
                & $sc stop {{AppInfo.ServiceName}} | Out-Null
                Start-Sleep -Seconds 2
                & $sc delete {{AppInfo.WatchdogServiceName}} | Out-Null
                & $sc delete {{AppInfo.ServiceName}} | Out-Null
                Remove-ItemProperty -Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run' -Name '{{AppInfo.RunValueName}}' | Out-Null
                for ($i = 0; $i -lt 15; $i++) {
                    Remove-Item -LiteralPath '{{programData}}' -Recurse -Force | Out-Null
                    if (-not (Test-Path -LiteralPath '{{programData}}')) { break }
                    Start-Sleep -Seconds 1
                }
                Remove-Item -LiteralPath $MyInvocation.MyCommand.Path -Force | Out-Null
                """;

            File.WriteAllText(scriptPath, script, new UTF8Encoding(false));
            var startInfo = new ProcessStartInfo
            {
                FileName = AppInfo.PowerShellExePath,
                Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                Log.Error("Limpeza da desinstalação: Process.Start devolveu null.");
                return false;
            }

            Log.Info("Limpeza da desinstalação agendada.");
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao agendar a limpeza da desinstalação.", ex);
            return false;
        }
    }

    /// <summary>Chamado pelo serviço ao iniciar: se havia desinstalação pendente, conclui e pede parada.</summary>
    public static bool TryCompletePendingDelete()
    {
        if (!File.Exists(AppInfo.PendingDeletePath)) return false;

        Log.Info("Desinstalação pendente detectada; concluindo.");
        try
        {
            SystemState.CreateDefault().RemoveProtection();
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao restaurar durante a desinstalação pendente.", ex);
        }

        if (!SpawnUninstallCleanup(Runner))
            Log.Error("Limpeza pendente: nova tentativa ficará para o próximo boot.");
        return true;
    }

    public static void WriteRunKey()
    {
        // Fusão: quem sobe no logon é a UI do Dynamic Island (o exe em execução neste setup elevado),
        // não a cópia de serviço em ProgramData. A bandeja é a da ilha, já com o Connect mesclado.
        string uiExe = Environment.ProcessPath ?? AppInfo.InstalledExePath;
        using var key = Registry.LocalMachine.CreateSubKey(AppInfo.RunKeyPath, writable: true);
        key?.SetValue(AppInfo.RunValueName, $"\"{uiExe}\"");
        Log.Info("Início automático registrado.");
    }

    public static void DeleteRunKey()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(AppInfo.RunKeyPath, writable: true);
            key?.DeleteValue(AppInfo.RunValueName, throwOnMissingValue: false);
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao remover o início automático.", ex);
        }
    }

    /// <summary>
    /// Para o serviço vigia e depois o principal e só devolve true quando ambos estão STOPPED. O vigia
    /// precisa parar primeiro: vivo, ele reiniciaria o principal no meio do reparo/desinstalação.
    /// </summary>
    private static bool StopExistingService() =>
        StopService(AppInfo.WatchdogServiceName) && StopService(AppInfo.ServiceName);

    private static bool StopService(string serviceName)
    {
        if (!ScService.IsInstalled(serviceName)) return true;

        int state = QueryStateWithRetry(serviceName);
        if (state == 2) // START_PENDING: deixa terminar de subir para poder parar limpo
        {
            ScService.WaitForState(Runner, running: true, TimeSpan.FromSeconds(20), serviceName);
            state = QueryStateWithRetry(serviceName);
        }

        TimeSpan stopTimeout = serviceName == AppInfo.ServiceName ? MainServiceStopTimeout : TimeSpan.FromSeconds(25);
        if (state == 3) return ScService.WaitForState(Runner, running: false, stopTimeout, serviceName);

        if (state == 4)
        {
            ScService.Stop(Runner, serviceName);
            if (!ScService.WaitForState(Runner, running: false, stopTimeout, serviceName))
            {
                Log.Error($"Instalação: o serviço {serviceName} não parou; abortando.");
                return false;
            }

            return true;
        }

        if (state == 1) return true; // STOPPED

        // Estado indeterminado (sc query falhou): não seguir, ou a troca aconteceria com o serviço
        // antigo ainda rodando e o novo só assumiria no próximo boot.
        Log.Error($"Instalação: estado do serviço {serviceName} indeterminado ({state}); abortando.");
        return false;
    }

    /// <summary>Consulta o estado do serviço com algumas repetições para absorver falhas transitórias do sc.</summary>
    private static int QueryStateWithRetry(string serviceName)
    {
        int state = ScService.GetStateCode(Runner, serviceName);
        for (int attempt = 0; state == -1 && attempt < 2; attempt++)
        {
            Thread.Sleep(400);
            state = ScService.GetStateCode(Runner, serviceName);
        }

        return state;
    }

    /// <summary>Cria as pastas, recusando reparse points e limpando restos de instalação antiga.</summary>
    private static string? PrepareTrustedDirectories(bool fresh)
    {
        try
        {
            var directory = AppInfo.ProgramDataDirectory;
            if (File.Exists(directory))
                return "Existe um arquivo onde deveria ficar a pasta do app: " + directory;

            if (Directory.Exists(directory))
            {
                var attributes = File.GetAttributes(directory);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    if (!fresh) return "A pasta do app é um reparse point inesperado; instalação abortada.";
                    Directory.Delete(directory, recursive: false); // apaga só o link
                }
                else if (fresh)
                {
                    ClearFreshInstallDirectory(directory);
                }
            }

            Directory.CreateDirectory(directory);
            Directory.CreateDirectory(AppInfo.StateDirectory);
            Directory.CreateDirectory(AppInfo.LogsDirectory);
            return null;
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao preparar a pasta de instalação.", ex);
            return "Não foi possível preparar a pasta de instalação: " + ex.Message;
        }
    }

    /// <summary>
    /// Instalação nova sobre a pasta que uma tentativa anterior deixou para trás. Se a bandeja antiga
    /// ainda estiver rodando a partir do exe, a pasta não pode ser apagada inteira (imagem em uso): o
    /// nome do exe é liberado, o resto é apagado e o exe antigo fica agendado para remoção no boot, em
    /// vez de abortar com "Access to the path is denied".
    /// </summary>
    private static void ClearFreshInstallDirectory(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Info("Instalação: a pasta anterior não pôde ser apagada inteira (exe em uso); limpando o resto: " + ex.Message);
        }

        var exe = AppInfo.InstalledExePath;
        if (File.Exists(exe))
        {
            var locked = $"{exe}.{DateTime.UtcNow.Ticks}.old";
            try
            {
                MoveWithRetry(exe, locked);
                if (TryDeleteFileIfPossible(locked) && !File.Exists(locked))
                    Log.Info("Instalação: exe antigo fora de uso, removido.");
                else if (PendingFileOperations.DeleteOnReboot(locked))
                    Log.Info("Instalação: exe antigo em uso será removido no próximo boot: " + locked);
            }
            catch (Exception ex)
            {
                Log.Error("Instalação: não foi possível liberar o exe antigo em uso.", ex);
            }
        }

        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            try
            {
                if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true);
                else File.Delete(entry);
            }
            catch (Exception ex)
            {
                Log.Info($"Instalação: resto não removido agora: '{entry}' ({ex.Message})");
            }
        }

        try
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: false);
        }
        catch
        {
            // A pasta pode ficar; ela será reaproveitada abaixo.
        }
    }

    /// <summary>
    /// Copia o exe em execução para o caminho instalado. Devolve null no sucesso ou a mensagem de erro;
    /// <paramref name="previousPath"/> recebe o arquivo antigo para o rollback poder restaurá-lo. O
    /// arquivo antigo só é apagado no fim da instalação (ver <c>Install</c>), para que uma falha tardia
    /// ainda consiga devolver a versão anterior.
    /// </summary>
    /// <summary>
    /// Copia as dependências que ficam ao lado do executável. Num build framework-dependent, o exe
    /// sozinho não roda: sem SysGuard.dll e o .runtimeconfig.json o host falha antes de chamar o
    /// dispatcher do serviço, e o SCM devolve 1053 depois de 25 s. Em build publicado single-file não
    /// há nada para copiar e a função não faz nada.
    /// </summary>
    internal static string? CopyCompanions(string sourceExePath) =>
        CopyCompanions(sourceExePath, AppInfo.InstalledExePath);

    internal static string? CopyCompanions(string sourceExePath, string installedExePath)
    {
        try
        {
            string? sourceDirectory = Path.GetDirectoryName(Path.GetFullPath(sourceExePath));
            string? targetDirectory = Path.GetDirectoryName(installedExePath);
            if (sourceDirectory is null || targetDirectory is null) return "caminho de instalação inválido";
            if (!Directory.Exists(sourceDirectory)) return "pasta de origem não existe: " + sourceDirectory;
            if (!Directory.Exists(targetDirectory)) return "pasta de instalação não existe: " + targetDirectory;

            string baseName = Path.GetFileNameWithoutExtension(sourceExePath);
            int copied = 0;

            foreach (var file in Directory.EnumerateFiles(sourceDirectory))
            {
                string name = Path.GetFileName(file);
                if (name.Equals(baseName + ".exe", StringComparison.OrdinalIgnoreCase)) continue;
                if (name.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase)) continue;

                bool isAssembly = name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
                bool isRuntimeConfig = name.StartsWith(baseName + ".", StringComparison.OrdinalIgnoreCase)
                                       && (name.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase)
                                           || name.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase));

                if (!isAssembly && !isRuntimeConfig) continue;

                File.Copy(file, Path.Combine(targetDirectory, name), overwrite: true);
                copied++;
            }

            if (copied > 0) Log.Info("Instalação: " + copied + " dependência(s) copiada(s) para junto do serviço.");
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return "Não foi possível copiar as dependências do serviço: " + ex.Message;
        }
    }

    private static string? CopyExecutable(string sourceExePath, out string? previousPath)
    {
        RecoverMissingExecutable(AppInfo.InstalledExePath);
        CleanupUpgradeLeftovers();
        return ReplaceInstalledExecutable(
            sourceExePath, AppInfo.InstalledExePath, out previousPath, retirePrevious: false);
    }

    /// <summary>
    /// Substitui o executável instalado mesmo quando a imagem antiga está em uso (bandeja ou serviço
    /// antigo rodando a partir dela). O Windows não deixa substituir nem apagar uma imagem em uso, mas
    /// deixa RENOMEAR: o exe antigo vai para <c>.old</c>, o novo ocupa o lugar e o <c>.old</c> é
    /// apagado — ou, se a imagem antiga ainda estiver rodando, a remoção fica agendada para o próximo
    /// boot. Era aqui que a atualização morria com "Access to the path is denied": substituir direto
    /// um exe em uso lança <see cref="UnauthorizedAccessException"/>, que o fallback antigo não pegava.
    /// </summary>
    internal static string? ReplaceInstalledExecutable(
        string sourceExePath,
        string targetExePath,
        out string? previousPath,
        bool allowDeleteOnReboot = true,
        bool retirePrevious = true)
    {
        previousPath = null;
        var source = Path.GetFullPath(sourceExePath);
        var target = Path.GetFullPath(targetExePath);
        if (string.Equals(source, target, StringComparison.OrdinalIgnoreCase)) return null;

        // Tentativa anterior pode ter morrido entre renomear e mover: o .old é a única cópia.
        RecoverMissingExecutable(target);

        // Nome único por processo: resto de tentativa anterior (mesmo travado) nunca atrapalha.
        var temporary = $"{target}.{Environment.ProcessId}.new";
        try
        {
            Log.Info($"Instalação: substituindo '{target}' com '{source}'.");
            TryDeleteFileIfPossible(temporary);
            File.Copy(source, temporary, overwrite: true);
            ClearReadOnly(target);

            string? previous = null;
            if (File.Exists(target))
            {
                previous = target + ".old";
                if (!TryDeleteFileIfPossible(previous))
                    previous = $"{target}.{DateTime.UtcNow.Ticks}.old";

                // Renomear é permitido com a imagem em uso — é o que torna a atualização possível.
                MoveWithRetry(target, previous);
                previousPath = previous;
            }

            try
            {
                MoveWithRetry(temporary, target);
            }
            catch
            {
                // Não deixa o caminho instalado vazio (nem sem serviço): o antigo volta ao lugar.
                RestoreFile(previous, target);
                previousPath = null;
                throw;
            }

            if (retirePrevious) RetirePrevious(previous, allowDeleteOnReboot);
            return null;
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao copiar o executável para ProgramData.", ex);
            TryDeleteFileIfPossible(temporary);
            var hint = ex is UnauthorizedAccessException or IOException
                ? " Feche o SysGuard (ícone perto do relógio) e tente de novo; se continuar, reinicie o computador."
                : string.Empty;
            return "Não foi possível copiar o executável: " + ex.Message + hint;
        }
    }

    /// <summary>Apaga o arquivo e confirma; devolve false quando ele continua existindo (em uso).</summary>
    private static bool TryDeleteFileIfPossible(string? path)
    {
        if (string.IsNullOrEmpty(path)) return true;

        try
        {
            if (!File.Exists(path)) return true;
            File.Delete(path);
            return !File.Exists(path);
        }
        catch (Exception ex)
        {
            Log.Info($"Arquivo em uso; não foi apagado agora: '{path}' ({ex.Message})");
            return false;
        }
    }

    private static void ClearReadOnly(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
        }
        catch (Exception ex)
        {
            Log.Info($"Não foi possível limpar o atributo somente-leitura de '{path}': {ex.Message}");
        }
    }

    /// <summary>Move com algumas tentativas: antivírus/OneDrive podem travar o arquivo por instantes.</summary>
    private static void MoveWithRetry(string source, string destination, int attempts = 5)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(source, destination, overwrite: false);
                return;
            }
            catch (Exception ex) when (attempt < attempts && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(150 * attempt);
            }
        }
    }

    /// <summary>Apaga o exe antigo; se a imagem ainda estiver em uso, agenda a remoção para o boot.</summary>
    private static void RetirePrevious(string? previous, bool allowDeleteOnReboot)
    {
        if (previous is null) return;
        ClearReadOnly(previous);
        if (TryDeleteFileIfPossible(previous))
        {
            Log.Info("Instalação: executável anterior removido.");
            return;
        }

        if (!allowDeleteOnReboot) return;
        if (PendingFileOperations.DeleteOnReboot(previous))
            Log.Info("Instalação: executável anterior em uso; será removido no próximo boot: " + previous);
    }

    /// <summary>
    /// Se uma tentativa anterior morreu entre renomear o alvo para <c>.old</c> e pôr o novo no lugar,
    /// o caminho instalado fica vazio e o <c>.old</c> é a única cópia válida. Devolve a mais recente
    /// ao lugar antes de qualquer substituição (ou de qualquer limpeza que a apagaria).
    /// </summary>
    internal static bool RecoverMissingExecutable(string targetExePath)
    {
        var target = Path.GetFullPath(targetExePath);
        var directory = Path.GetDirectoryName(target);
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory) || File.Exists(target)) return false;

        try
        {
            var prefix = target + ".";
            var candidates = Directory.EnumerateFiles(directory, Path.GetFileName(target) + ".*")
                .Where(path =>
                    path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                    && path.EndsWith(".old", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .ToList();
            foreach (var candidate in candidates)
            {
                try
                {
                    MoveWithRetry(candidate, target);
                    Log.Info("Instalação: executável anterior devolvido ao lugar (faltava no caminho instalado): " + candidate);
                    return true;
                }
                catch (Exception ex)
                {
                    Log.Error($"Instalação: não foi possível devolver '{candidate}' ao lugar.", ex);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error("Instalação: falha ao procurar o executável anterior para recuperar.", ex);
        }

        return false;
    }

    /// <summary>Devolve o exe antigo ao lugar quando a troca pela metade falha (sem deixar caminho vazio).</summary>
    private static void RestoreFile(string? previous, string target)
    {
        if (previous is null || !File.Exists(previous) || File.Exists(target)) return;
        try
        {
            MoveWithRetry(previous, target);
            Log.Info("Instalação: executável anterior devolvido ao lugar após falha na troca.");
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao devolver o executável anterior ao lugar.", ex);
        }
    }

    /// <summary>Remove restos de tentativas anteriores (.old/.new/.failed) que já possam ser apagados.</summary>
    private static void CleanupUpgradeLeftovers()
    {
        try
        {
            var directory = Path.GetDirectoryName(AppInfo.InstalledExePath);
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)) return;

            var prefix = AppInfo.InstalledExePath + ".";
            var pattern = Path.GetFileName(AppInfo.InstalledExePath) + ".*";
            foreach (var path in Directory.EnumerateFiles(directory, pattern))
            {
                if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                var suffix = path[prefix.Length..];
                bool previous = suffix.EndsWith(".old", StringComparison.OrdinalIgnoreCase);
                bool leftover = previous
                                || suffix.EndsWith(".new", StringComparison.OrdinalIgnoreCase)
                                || suffix.EndsWith(".failed", StringComparison.OrdinalIgnoreCase);
                if (!leftover) continue;

                // Com o caminho instalado vazio, o .old é a única cópia do programa: não apagar.
                if (previous && !File.Exists(AppInfo.InstalledExePath))
                {
                    Log.Info("Instalação: mantendo o executável anterior até recuperá-lo: " + path);
                    continue;
                }

                if (TryDeleteFileIfPossible(path))
                    Log.Info("Instalação: resto de atualização anterior removido: " + path);
            }
        }
        catch (Exception ex)
        {
            Log.Error("Não foi possível limpar restos de atualização anteriores.", ex);
        }
    }

    /// <summary>
    /// Dono vira Administradores e ACL: só SYSTEM/Administradores no estado; Usuários podem executar
    /// o exe. Qualquer falha aborta a instalação (antes só era registrada em log).
    /// </summary>
    private static bool ApplyAcls()
    {
        bool ok = true;

        var takeown = Path.Combine(Environment.SystemDirectory, "takeown.exe");
        var owner = Runner.Run(takeown, $"/f \"{AppInfo.ProgramDataDirectory}\" /r /d Y /a", 60_000);
        if (!owner.Success)
        {
            Log.Error("takeown falhou: " + owner.Output);
            ok = false;
        }

        string[] privileged = ["*S-1-5-18:(OI)(CI)F", "*S-1-5-32-544:(OI)(CI)F"];
        ok &= GrantDirectory(AppInfo.ProgramDataDirectory, [.. privileged, "*S-1-5-32-545:(OI)(CI)RX"]);
        ok &= GrantDirectory(AppInfo.StateDirectory, privileged);
        ok &= GrantDirectory(AppInfo.LogsDirectory, privileged);

        var attrib = Path.Combine(Environment.SystemDirectory, "attrib.exe");
        var hidden = Runner.Run(attrib, $"+h \"{AppInfo.ProgramDataDirectory}\"", 10_000);
        if (!hidden.Success) Log.Info("attrib +h falhou (pasta continuará visível): " + hidden.Output);

        return ok;
    }

    private static bool GrantDirectory(string path, string[] grants)
    {
        bool ok = true;
        ok &= RunIcacls(path, "/inheritance:r");
        foreach (var grant in grants) ok &= RunIcacls(path, "/grant:r " + grant);
        return ok;
    }

    private static bool RunIcacls(string path, string arguments)
    {
        var icacls = Path.Combine(Environment.SystemDirectory, "icacls.exe");
        var result = Runner.Run(icacls, $"\"{path}\" {arguments}", 30_000);
        if (!result.Success) Log.Error($"icacls falhou em '{path}': {result.Output}");
        return result.Success;
    }

    /// <summary>Estado original completo: hosts + DNS + políticas guardados.</summary>
    private static bool HasCompleteState() =>
        File.Exists(AppInfo.HostsBackupPath)
        && File.Exists(AppInfo.DnsStatePath)
        && File.Exists(AppInfo.PoliciesStatePath);

    private static bool WaitForPipe(TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        string lastResponse = "<nenhuma tentativa>";
        while (DateTimeOffset.UtcNow < deadline)
        {
            lastResponse = PipeClient.Send("PING", 2000);
            if (lastResponse == "OK") return true;
            Thread.Sleep(500);
        }

        Log.Error("Instalação: o pipe do serviço não respondeu. Última resposta: " + lastResponse);
        return false;
    }

    /// <summary>Espera o serviço responder PROTEGIDO e sem camada degradada.</summary>
    private static bool WaitForHealthy(TimeSpan timeout, out string lastStatus)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        lastStatus = "<nenhuma resposta>";

        while (DateTimeOffset.UtcNow < deadline)
        {
            lastStatus = PipeClient.Send("STATUS", 2500);
            if (lastStatus is "OK PROTECTED" or "OK PROTECTED VPN" or "OK UNPROTECTED") return true;

            Thread.Sleep(700);
        }

        // Without this the failure reads as "the layers did not confirm" and nobody knows which layer failed.
        Log.Error("Instalação: STATUS não confirmou o serviço em " + Math.Round(timeout.TotalSeconds) + " s. Última resposta: " + lastStatus);
        return false;
    }

    /// <summary>Depois de uma falha: repõe o exe anterior e, se era reparo, tenta religar a instalação anterior.
    /// Se nenhum arquivo foi substituído, desfazer é não fazer nada (só religar o que estiver parado).</summary>
    private static void Rollback(SystemState? state, bool wasInstalled, string? previousExe, bool watchdogWasInstalled, bool arquivosSubstituidos)
    {
        PreserveServiceLog();
        if (!arquivosSubstituidos)
        {
            // A instalação não tocou o sistema: instalação anterior intacta, nenhum registro ou
            // proteção pode ser removido daqui. Se o serviço foi parado no caminho, religa.
            Log.Info("Rollback: nenhuma alteração foi feita antes da falha; nada a desfazer.");
            bool restarted = wasInstalled && TryRestartExistingService();
            if (!restarted && watchdogWasInstalled)
            {
                // O vigia acompanha STOP_PENDING e tenta religar o principal quando ele terminar de parar.
                var watchdogStart = ScService.Start(Runner, AppInfo.WatchdogServiceName);
                if (!watchdogStart.Success && !ScService.IsRunning(Runner, AppInfo.WatchdogServiceName))
                    Log.Error("Rollback: não foi possível religar o vigia: " + watchdogStart.Output);
            }
            TryDeleteFile(AppInfo.InstallLockPath);
            return;
        }

        try
        {
            if (previousExe is not null && File.Exists(previousExe))
            {
                // O exe novo pode já estar rodando como serviço (falha em WaitForPipe/WaitForHealthy).
                // Trocar o arquivo com o serviço novo vivo deixaria disco e memória diferentes: para
                // os dois serviços e espera STOPPED antes de devolver o anterior.
                if (StopForRollback())
                {
                    RestoreInstalledExecutable(previousExe);
                    if (!watchdogWasInstalled)
                    {
                        // Vigia criado nesta tentativa não existe na versão anterior (ex.: 1.0.0).
                        ScService.Delete(Runner, AppInfo.WatchdogServiceName);
                    }
                }
                else
                {
                    // Sem parar o serviço, o exe novo fica no disco (coerente com o que está rodando);
                    // o antigo é descartado e um reboot acerta o resto.
                    Log.Error("Rollback: serviço não parou; mantendo o exe novo e descartando o anterior.");
                    RetirePrevious(previousExe, allowDeleteOnReboot: true);
                }
            }

            if (wasInstalled && TryRestartExistingService())
            {
                Log.Info("Rollback: instalação anterior religada com sucesso.");
                return;
            }

            ScService.Stop(Runner, AppInfo.WatchdogServiceName);
            ScService.Stop(Runner);
            if (!ScService.WaitForState(Runner, running: false, MainServiceStopTimeout))
                Log.Error("Rollback: o serviço não parou; a remoção pode falhar.");
            if (!ScService.WaitForState(Runner, running: false, TimeSpan.FromSeconds(15), AppInfo.WatchdogServiceName))
                Log.Error("Rollback: o serviço vigia não parou; a remoção pode falhar.");
            ScService.Delete(Runner, AppInfo.WatchdogServiceName);
            ScService.Delete(Runner);
            DeleteRunKey();
            (state ?? SystemState.CreateDefault()).RemoveProtection();
        }
        catch (Exception ex)
        {
            Log.Error("Rollback da instalação falhou.", ex);
        }

        TryDeleteDirectory(AppInfo.ProgramDataDirectory);
        TryDeleteFile(AppInfo.InstallLockPath);
    }

    /// <summary>
    /// Para o vigia e o principal e espera os dois STOPPED (usado antes de devolver o exe antigo).
    /// Devolve false se algum não parou: aí a troca de arquivo não deve acontecer.
    /// </summary>
    private static bool StopForRollback()
    {
        ScService.Stop(Runner, AppInfo.WatchdogServiceName);
        ScService.Stop(Runner);
        bool watchdogStopped = ScService.WaitForState(
            Runner, running: false, TimeSpan.FromSeconds(15), AppInfo.WatchdogServiceName);
        bool stopped = ScService.WaitForState(Runner, running: false, MainServiceStopTimeout);
        if (!watchdogStopped) Log.Error("Rollback: o serviço vigia não parou a tempo.");
        if (!stopped) Log.Error("Rollback: o serviço não parou a tempo.");
        return stopped && watchdogStopped;
    }

    /// <summary>
    /// Repõe o exe anterior no caminho instalado depois de uma falha. Sem isso, uma falha depois da
    /// troca deixaria a máquina com o exe novo e sem a instalação anterior.
    /// </summary>
    private static void RestoreInstalledExecutable(string? previousExe)
    {
        if (previousExe is null || !File.Exists(previousExe)) return;

        try
        {
            var target = AppInfo.InstalledExePath;
            // Nome único: um .failed de outro rollback pode estar em uso (imagem viva).
            var failed = $"{target}.{Environment.ProcessId}.failed";
            TryDeleteFileIfPossible(failed);
            if (File.Exists(target))
            {
                try
                {
                    MoveWithRetry(target, failed);
                }
                catch (Exception ex)
                {
                    Log.Error("Rollback: o exe novo não saiu do caminho; exe anterior não restaurado.", ex);
                    return;
                }
            }

            try
            {
                MoveWithRetry(previousExe, target);
            }
            catch
            {
                if (!File.Exists(target) && File.Exists(failed)) MoveWithRetry(failed, target);
                throw;
            }

            TryDeleteFileIfPossible(failed);
            Log.Info("Rollback: executável anterior restaurado no caminho instalado.");
        }
        catch (Exception ex)
        {
            Log.Error("Rollback: não foi possível restaurar o executável anterior.", ex);
        }
    }

    /// <summary>Copia os logs dos serviços para %TEMP% antes de apagar a pasta (diagnóstico pós-falha).</summary>
    private static void PreserveServiceLog()
    {
        CopyLog(AppInfo.ServiceLogPath, "SysGuard-service.log");
        CopyLog(AppInfo.WatchdogLogPath, "SysGuard-watchdog.log");
    }

    private static void CopyLog(string source, string targetName)
    {
        try
        {
            if (!File.Exists(source)) return;
            var target = Path.Combine(Path.GetTempPath(), targetName);
            File.Copy(source, target, overwrite: true);
            Log.Info("Log do serviço preservado em " + target);
        }
        catch (Exception ex)
        {
            Log.Error("Não foi possível preservar o log do serviço.", ex);
        }
    }

    private static bool TryRestartExistingService()
    {
        try
        {
            if (!ScService.IsInstalled()) return false;
            ScService.Start(Runner);
            if (!ScService.WaitForState(Runner, running: true, TimeSpan.FromSeconds(20))
                || !WaitForPipe(TimeSpan.FromSeconds(15)))
            {
                return false;
            }

            if (ScService.IsInstalled(AppInfo.WatchdogServiceName))
            {
                ScService.Start(Runner, AppInfo.WatchdogServiceName);
                ScService.WaitForState(Runner, running: true, TimeSpan.FromSeconds(15), AppInfo.WatchdogServiceName);
            }

            return true;
        }
        catch (Exception ex)
        {
            Log.Error("Rollback: falha ao religar o serviço anterior.", ex);
            return false;
        }
    }

    /// <summary>
    /// Marca "instalação/reparo/remoção em andamento": os dois serviços se vigiam e não podem religar um
    /// ao outro durante uma parada intencional. O marcador é removido em todos os caminhos de saída.
    /// </summary>
    private static void WriteInstallLock()
    {
        try
        {
            Directory.CreateDirectory(AppInfo.ProgramDataDirectory);
            File.WriteAllText(
                AppInfo.InstallLockPath,
                DateTimeOffset.Now.ToString("O") + "\n",
                new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            Log.Error("Instalação: não foi possível gravar o marcador de instalação.", ex);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex)
        {
            Log.Error($"Não foi possível apagar '{path}'.", ex);
        }
    }

    private static bool TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"Não foi possível apagar '{path}'.", ex);
            return false;
        }
    }
}
