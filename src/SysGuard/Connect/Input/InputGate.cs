namespace SysGuard.Connect;

/// <summary>
/// Decide se um pedido de captura (<c>ENTER</c>) pode ser aceito. Pura de propósito: a regra é curta,
/// mas errar aqui significa entregar o teclado e o mouse da máquina para o par errado.
/// </summary>
internal static class InputGate
{
    public const string DisabledReason = "controle remoto desligado nesta máquina";
    public const string NotPairedReason = "par não pinado";
    public const string NotAuthorizedReason = "par sem autorização de controle remoto";
    public const string BadEpochReason = "epoch inválido para esta sessão";
    public const string PausedReason = "pausado: aplicativo em tela cheia";

    /// <summary>
    /// Aceita só quando: o recurso está ligado, o par está pinado, o par tem a autorização de input e o
    /// epoch avança (nada de repetir um ENTER antigo).
    /// </summary>
    public static bool CanAccept(
        bool enabled,
        bool paired,
        bool authorized,
        int epoch,
        int lastAcceptedEpoch,
        out string? reason) =>
        CanAccept(enabled, paired, authorized, epoch, lastAcceptedEpoch, paused: false, out reason);

    public static bool CanAccept(
        bool enabled,
        bool paired,
        bool authorized,
        int epoch,
        int lastAcceptedEpoch,
        bool paused,
        out string? reason) =>
        CanAccept(enabled, paired, authorized, epoch, lastAcceptedEpoch, paused, force: false, out reason);

    /// <summary>
    /// <paramref name="force"/> é o pedido explícito do usuário (Shift na borda): ele contorna **só** a
    /// pausa de tela cheia, nunca o pareamento, a autorização, o "aceitar controle" ou o epoch. Quem
    /// chama decide por quanto tempo a força vale; o gate só responde se pode começar.
    /// </summary>
    public static bool CanAccept(
        bool enabled,
        bool paired,
        bool authorized,
        int epoch,
        int lastAcceptedEpoch,
        bool paused,
        bool force,
        out string? reason)
    {
        if (paused && !force)
        {
            reason = PausedReason;
            return false;
        }

        if (!enabled)
        {
            reason = DisabledReason;
            return false;
        }

        if (!paired)
        {
            reason = NotPairedReason;
            return false;
        }

        if (!authorized)
        {
            reason = NotAuthorizedReason;
            return false;
        }

        if (epoch < 0 || epoch <= lastAcceptedEpoch)
        {
            reason = BadEpochReason;
            return false;
        }

        reason = null;
        return true;
    }
}
