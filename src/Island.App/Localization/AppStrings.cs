namespace Island.App.Localization;

/// <summary>
/// Textos visíveis em pt-BR das janelas de configurações e do menu da ilha.
/// Fonte única para XAML (x:Static) e code-behind, para não misturar idiomas na mesma tela.
/// </summary>
public static class AppStrings
{
    // SettingsWindow.xaml
    public const string SettingsWindowTitle = "Dynamic Island — Configurações";
    public const string SettingsHeader = "Configurações";
    public const string SettingsSubtitle = "As alterações valem na hora.";
    public const string SettingsSectionPosition = "POSIÇÃO";
    public const string SettingsRowDisplay = "Monitor";
    public const string SettingsRowTopMargin = "Margem superior";
    public const string SettingsSectionSize = "TAMANHO";
    public const string SettingsRowCompactWidth = "Largura recolhida";
    public const string SettingsRowCompactHeight = "Altura recolhida";
    public const string SettingsSectionTiming = "TEMPOS";
    public const string SettingsRowVolumeDisplay = "Exibição do volume";
    public const string SettingsRowMediaPreview = "Prévia da mídia";
    public const string SettingsSectionBehavior = "COMPORTAMENTO";
    public const string SettingsRowHideInFullscreen = "Ocultar em tela cheia";
    public const string SettingsDescHideInFullscreen = "Sai da frente enquanto um aplicativo está em tela cheia.";
    public const string SettingsRowReduceAnimations = "Reduzir animações";
    public const string SettingsDescReduceAnimations = "Usa aparecimentos e sumiços simples em vez de movimento.";
    public const string SettingsRowStartWithWindows = "Iniciar com o Windows";
    public const string SettingsDescStartWithWindows = "Abre o Dynamic Island ao entrar no Windows.";
    public const string SettingsRowShowVolume = "Mostrar volume";
    public const string SettingsDescShowVolume = "Mostra o indicador de volume quando ele muda.";
    public const string SettingsRowShowMedia = "Mostrar mídia";
    public const string SettingsDescShowMedia = "Mostra a faixa que está tocando no momento.";
    public const string SettingsSectionPomodoroSounds = "SONS DO POMODORO";
    public const string SettingsRowPomodoroSound = "Avisos sonoros";
    public const string SettingsDescPomodoroSound = "Toques curtos ao trocar de etapa.";
    public const string SettingsAutomationPomodoroSound = "Avisos sonoros do Pomodoro";
    public const string SettingsRowBreakSound = "Ao entrar no descanso";
    public const string SettingsAutomationBreakSound = "Som ao entrar no descanso";
    public const string SettingsPreviewSoundText = "Ouvir";
    public const string SettingsAutomationPreviewBreakSound = "Ouvir som do descanso";
    public const string SettingsRowFocusSound = "Ao voltar ao foco";
    public const string SettingsAutomationFocusSound = "Som ao voltar ao foco";
    public const string SettingsAutomationPreviewFocusSound = "Ouvir som do foco";
    public const string SettingsPomodoroSoundHelp = "Escolher salva a preferência. Ouvir toca uma amostra, mesmo com os avisos silenciados.";
    public const string SettingsSectionQuickNotes = "NOTAS RÁPIDAS";
    public const string SettingsRowCaptureShortcut = "Atalho global de captura";
    public const string SettingsDescCaptureShortcut = "Ctrl+Alt+N abre uma nota rápida de qualquer aplicativo.";
    public const string SettingsAutomationCaptureShortcut = "Atalho global de captura de notas rápidas";
    public const string SettingsHelpCaptureShortcut = "Ativa ou desativa Ctrl+Alt+N. A Estante continua disponível.";
    public const string SettingsSectionIdleCapsule = "CÁPSULA OCIOSA";
    public const string SettingsRowIdleWeather = "Clima e horário do pomodoro";
    public const string SettingsDescIdleWeather = "Com a ilha recolhida e sem música nem pomodoro, mostra a temperatura e a chance de chuva, ou o horário de um pomodoro agendado. Usa a internet.";
    public const string SettingsAutomationIdleWeather = "Clima e horário do pomodoro na cápsula ociosa";
    public const string SettingsRowWeatherCity = "Cidade do clima";
    public const string SettingsDescWeatherCity = "Em branco, usa a localização aproximada pelo IP (uma consulta ao ipwho.is).";
    public const string SettingsAutomationWeatherCity = "Cidade do clima";
    public const string SettingsSectionPhone = "CELULAR";
    public const string SettingsRowBlockPhone = "Bloquear celular no Angry";
    public const string SettingsDescBlockPhone = "O celular fica bloqueado durante o foco e até os três minutos finais de cada pausa cronometrada. O app Foco precisa do serviço de acessibilidade ligado (Nível 2 recomendado), senão nada é aplicado. O bloqueio extra continua ativo durante toda a pausa.";
    public const string SettingsRowPhoneToken = "Token do celular";
    public const string SettingsDescPhoneToken = "No app Foco do celular: Bloqueio por horário → Copiar token do celular. Cole aqui.";
    public const string SettingsButtonSendPhoneTest = "Enviar bloqueio de teste de 1 minuto";
    public const string SettingsSectionUpdates = "ATUALIZAÇÕES";
    public const string SettingsRowAppUpdates = "Atualizações do app";
    public const string SettingsDescAppUpdates = "O app consulta o GitHub sozinho a cada poucas horas. Verifique agora para procurar na hora.";
    public const string SettingsButtonCheckForUpdates = "Verificar atualizações";
    public const string SettingsButtonResetToDefaults = "Restaurar padrões";
    public const string SettingsMonitorMissingWarning = "O monitor salvo não está mais conectado. A ilha foi movida para o monitor principal.";

    // SettingsWindow.xaml.cs
    public const string SettingsPhoneTestConfirm = "Isto bloqueia seu celular por 1 minuto. Dá para encerrar antes digitando a frase no celular.\n\nEnviar o teste?";

    // IslandContextMenu.xaml
    public const string MenuCustomizeShelf = "Personalizar estante";
    public const string MenuOpenClipboard = "Abrir área de transferência";
    public const string MenuTasks = "Tarefas do foco";
    public const string MenuOpenMentalSite = "Abrir Rotina Blindada (HTTPS)";
    public const string MenuStopMentalSite = "Encerrar site Rotina Blindada";
    public const string MenuMinimize = "Minimizar";
    public const string MenuResetPosition = "Restaurar posição";
    public const string MenuInstallUpdate = "Instalar atualização";
    public const string MenuCheckForUpdates = "Verificar atualizações";
    public const string MenuOpenSettings = "Abrir configurações";

    /// <summary>"Instalar atualização" with the known version appended when there is one.</summary>
    public static string FormatInstallUpdate(string? version) =>
        version is null ? MenuInstallUpdate : $"{MenuInstallUpdate} ({version})";
}
