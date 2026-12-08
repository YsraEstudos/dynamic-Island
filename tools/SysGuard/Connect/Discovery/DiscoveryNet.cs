using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace SysGuard.Connect;

/// <summary>
/// Uma interface IPv4 vista pela descoberta. Interface desligada, loopback, túnel/VPN e máscara
/// inválida entram na lista com <see cref="IsUsable"/> falso e o motivo — o usuário vê por que a
/// descoberta não pode usar aquela rede em vez de o app simplesmente ignorá-la.
/// </summary>
internal sealed record DiscoveryInterface
{
    public required string Id { get; init; }

    /// <summary>Nome da conexão (o que aparece em "Adaptadores de rede"), ex.: "Wi-Fi".</summary>
    public required string Name { get; init; }

    public required string Description { get; init; }

    public required IPAddress Address { get; init; }

    public required IPAddress Mask { get; init; }

    public required int PrefixLength { get; init; }

    public required IPAddress Broadcast { get; init; }

    public required bool IsUsable { get; init; }

    /// <summary>Motivo de não ser utilizável; vazio quando é.</summary>
    public string Reason { get; init; } = string.Empty;

    /// <summary>Endereço no formato CIDR, por exemplo <c>192.168.0.10/24</c>.</summary>
    public string Cidr => Address + "/" + PrefixLength;

    /// <summary>Endereço de broadcast dirigido usado no envio.</summary>
    public string BroadcastText => Broadcast.ToString();

    public string Display => IsUsable
        ? Name + " — " + Cidr
        : Name + " — " + Cidr + " (indisponível: " + Reason + ")";

    /// <summary>Casa por nome, descrição ou endereço (o usuário digita o que vê na tela).</summary>
    public bool Matches(string token)
    {
        if (string.IsNullOrWhiteSpace(token)) return false;
        string value = token.Trim();
        return string.Equals(Name, value, StringComparison.OrdinalIgnoreCase)
               || string.Equals(Description, value, StringComparison.OrdinalIgnoreCase)
               || string.Equals(Id, value, StringComparison.OrdinalIgnoreCase)
               || string.Equals(Address.ToString(), value, StringComparison.Ordinal)
               || string.Equals(Cidr, value, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Aritmética de sub-rede IPv4 da descoberta. Tudo aqui é função pura (sem socket, sem registro),
/// porque é o ponto onde um erro manda broadcast para a rede errada — e é o que os testes cobrem.
/// </summary>
internal static class DiscoveryNet
{
    public static bool TryToUInt32(IPAddress address, out uint value)
    {
        value = 0;
        if (address is null || address.AddressFamily != AddressFamily.InterNetwork) return false;

        var bytes = address.GetAddressBytes();
        if (bytes.Length != 4) return false;

        value = ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
        return true;
    }

    public static IPAddress FromUInt32(uint value) =>
        new([(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value]);

    /// <summary>Prefixo só existe com máscara contígua (1s à esquerda).</summary>
    public static bool TryPrefixLength(IPAddress mask, out int prefixLength)
    {
        prefixLength = 0;
        return TryToUInt32(mask, out uint bits) && TryPrefixLength(bits, out prefixLength);
    }

    internal static bool TryPrefixLength(uint mask, out int prefixLength)
    {
        prefixLength = 0;
        uint inverted = ~mask;
        // Máscara válida = 1s seguidos de 0s; invertida, 0s seguidos de 1s, ou seja 2^k - 1 (ou 0).
        if ((inverted & (inverted + 1)) != 0) return false;

        prefixLength = System.Numerics.BitOperations.PopCount(mask);
        return true;
    }

    /// <summary>Broadcast dirigido da sub-rede de <paramref name="address"/>.</summary>
    public static bool TryComputeBroadcast(IPAddress address, IPAddress mask, out IPAddress? broadcast)
    {
        broadcast = null;
        if (!TryToUInt32(address, out uint addressBits)) return false;
        if (!TryToUInt32(mask, out uint maskBits)) return false;
        if (!TryPrefixLength(maskBits, out int prefixLength)) return false;

        // /31 e /32 não têm broadcast dirigido útil (RFC 3021 cobre /31 ponto a ponto).
        if (prefixLength >= 31) return false;

        uint network = addressBits & maskBits;
        broadcast = FromUInt32(network | ~maskBits);
        return true;
    }

    /// <summary>RFC 1918 mais link-local (169.254/16), que é onde o Windows se autonumera.</summary>
    public static bool IsPrivateIPv4(IPAddress address)
    {
        if (!TryToUInt32(address, out uint bits)) return false;

        return (bits >> 24) == 10
               || (bits >> 20) == 0xAC1   // 172.16.0.0/12
               || (bits >> 16) == 0xC0A8  // 192.168.0.0/16
               || (bits >> 16) == 0xA9FE; // 169.254.0.0/16
    }

    public static bool IsLoopbackIPv4(IPAddress address) =>
        TryToUInt32(address, out uint bits) && (bits >> 24) == 127;

    public static bool IsUnspecified(IPAddress address) =>
        TryToUInt32(address, out uint bits) && bits == 0;

    public static bool IsMulticast(IPAddress address) =>
        TryToUInt32(address, out uint bits) && (bits >> 28) == 0xE; // 224.0.0.0/4

    public static bool IsBroadcast(IPAddress address) =>
        TryToUInt32(address, out uint bits) && bits == 0xFFFFFFFF;

    /// <summary>
    /// Origem aceitável de um anúncio: rede privada e não multicast/broadcast/indefinido. Loopback só
    /// entra quando o chamador pede (diagnóstico e testes), porque a prévia real é LAN.
    /// </summary>
    public static bool IsAcceptableSource(IPAddress address, bool allowLoopback) =>
        address is not null
        && address.AddressFamily == AddressFamily.InterNetwork
        && !IsUnspecified(address)
        && !IsBroadcast(address)
        && !IsMulticast(address)
        && (allowLoopback ? IsLoopbackIPv4(address) || IsPrivateIPv4(address) : IsPrivateIPv4(address));

    public static bool IsSameSubnet(IPAddress first, IPAddress second, IPAddress mask)
    {
        if (!TryToUInt32(first, out uint a) || !TryToUInt32(second, out uint b) || !TryToUInt32(mask, out uint m))
            return false;

        return (a & m) == (b & m);
    }

    /// <summary>Lista as interfaces IPv4 do computador, com o motivo quando não servem.</summary>
    public static IReadOnlyList<DiscoveryInterface> EnumerateInterfaces()
    {
        var found = new List<DiscoveryInterface>();
        NetworkInterface[] adapters;
        try
        {
            adapters = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException)
        {
            ConnectLog.Warn("Connect: não foi possível enumerar interfaces: " + ex.Message);
            return found;
        }

        foreach (var adapter in adapters)
        {
            IPInterfaceProperties properties;
            try
            {
                properties = adapter.GetIPProperties();
            }
            catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException)
            {
                continue;
            }

            foreach (var unicast in properties.UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork) continue;

                var address = unicast.Address;
                var mask = unicast.IPv4Mask ?? IPAddress.Any;
                bool maskValid = TryPrefixLength(mask, out int prefixLength);
                bool hasBroadcast = TryComputeBroadcast(address, mask, out var broadcast);

                string reason = string.Empty;
                if (adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback) reason = "loopback";
                else if (adapter.NetworkInterfaceType == NetworkInterfaceType.Tunnel) reason = "túnel/VPN";
                else if (adapter.OperationalStatus != OperationalStatus.Up) reason = "interface desligada";
                else if (IsUnspecified(address)) reason = "sem endereço";
                else if (IsMulticast(address) || IsBroadcast(address)) reason = "endereço não utilizável";
                else if (!maskValid) reason = "máscara IPv4 inválida";
                else if (!hasBroadcast) reason = "sub-rede sem broadcast dirigido";

                found.Add(new DiscoveryInterface
                {
                    Id = adapter.Id,
                    Name = adapter.Name,
                    Description = adapter.Description,
                    Address = address,
                    Mask = mask,
                    PrefixLength = maskValid ? prefixLength : 0,
                    Broadcast = broadcast ?? IPAddress.None,
                    IsUsable = reason.Length == 0,
                    Reason = reason,
                });
            }
        }

        return found
            .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Address.ToString(), StringComparer.Ordinal)
            .ToList();
    }
}
