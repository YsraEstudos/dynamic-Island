namespace SysGuard.Connect;

/// <summary>
/// Capacidades que um par pode anunciar. Na Fase 0 só <see cref="Preview"/> é usada: o anúncio diz
/// apenas "esta máquina participa da prévia de descoberta". Nenhuma delas é permissão — autorização
/// por par vem depois do pareamento, em fases posteriores.
/// </summary>
[Flags]
internal enum ConnectCapability : ushort
{
    None = 0,

    /// <summary>Participa da prévia de descoberta; nada além disso é aceito.</summary>
    Preview = 1 << 0,

    /// <summary>Reservada para controle de mouse/teclado (fase 2).</summary>
    Input = 1 << 1,

    /// <summary>Reservada para clipboard (fase 3).</summary>
    Clipboard = 1 << 2,

    /// <summary>Reservada para receber arquivos (fase 4).</summary>
    FileReceive = 1 << 3,

    /// <summary>Reservada para enviar arquivos (fase 4).</summary>
    FileSend = 1 << 4,
}

internal static class ConnectCapabilities
{
    /// <summary>Texto curto para a lista da prévia; bits desconhecidos aparecem como hex.</summary>
    public static string Describe(ConnectCapability capabilities)
    {
        if (capabilities == ConnectCapability.None) return "nenhuma";

        var parts = new List<string>(5);
        if (capabilities.HasFlag(ConnectCapability.Preview)) parts.Add("prévia");
        if (capabilities.HasFlag(ConnectCapability.Input)) parts.Add("input");
        if (capabilities.HasFlag(ConnectCapability.Clipboard)) parts.Add("clipboard");
        if (capabilities.HasFlag(ConnectCapability.FileReceive)) parts.Add("receber arquivos");
        if (capabilities.HasFlag(ConnectCapability.FileSend)) parts.Add("enviar arquivos");

        int unknown = (int)capabilities & ~(int)(ConnectCapability.Preview | ConnectCapability.Input
            | ConnectCapability.Clipboard | ConnectCapability.FileReceive | ConnectCapability.FileSend);
        if (unknown != 0) parts.Add("desconhecida(0x" + unknown.ToString("X4") + ")");

        return parts.Count == 0 ? "nenhuma" : string.Join(", ", parts);
    }
}
