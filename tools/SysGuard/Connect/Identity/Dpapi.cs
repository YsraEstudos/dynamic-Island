using System.ComponentModel;
using System.Runtime.InteropServices;

namespace SysGuard.Connect;

/// <summary>
/// DPAPI do usuário atual via crypt32 (o pacote <c>ProtectedData</c> não faz parte do framework
/// compartilhado e o exe é publicado sem pacotes). Protege a chave privada da identidade contra outro
/// usuário da máquina — <b>não</b> contra código rodando como o dono, como o plano já diz.
/// </summary>
internal static class Dpapi
{
    private const int CryptProtectUiForbidden = 0x1;

    /// <summary>Entropia fixa do Connect: um blob de outro app/usuário não descriptografa aqui.</summary>
    private static ReadOnlySpan<byte> Entropy => "GuardionConnect/v1"u8;

    public static bool TryProtect(byte[] plaintext, out byte[]? ciphertext, out string? error)
    {
        ciphertext = null;
        error = null;

        var input = new DataBlob();
        var entropy = new DataBlob();
        IntPtr inputBuffer = IntPtr.Zero;
        IntPtr entropyBuffer = IntPtr.Zero;
        try
        {
            inputBuffer = CopyToUnmanaged(plaintext, out input);
            entropyBuffer = CopyToUnmanaged(Entropy.ToArray(), out entropy);

            if (!CryptProtectData(ref input, "Guardion Connect", ref entropy, IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden, out var output))
            {
                error = new Win32Exception(Marshal.GetLastWin32Error()).Message;
                return false;
            }

            try
            {
                ciphertext = CopyFromUnmanaged(output);
                return true;
            }
            finally
            {
                if (output.Data != IntPtr.Zero) LocalFree(output.Data);
            }
        }
        catch (Exception ex) when (ex is OutOfMemoryException or DllNotFoundException or EntryPointNotFoundException)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            Free(inputBuffer);
            Free(entropyBuffer);
        }
    }

    public static bool TryUnprotect(byte[] ciphertext, out byte[]? plaintext, out string? error)
    {
        plaintext = null;
        error = null;

        var input = new DataBlob();
        var entropy = new DataBlob();
        IntPtr inputBuffer = IntPtr.Zero;
        IntPtr entropyBuffer = IntPtr.Zero;
        try
        {
            inputBuffer = CopyToUnmanaged(ciphertext, out input);
            entropyBuffer = CopyToUnmanaged(Entropy.ToArray(), out entropy);

            if (!CryptUnprotectData(ref input, IntPtr.Zero, ref entropy, IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden, out var output))
            {
                error = new Win32Exception(Marshal.GetLastWin32Error()).Message;
                return false;
            }

            try
            {
                plaintext = CopyFromUnmanaged(output);
                return true;
            }
            finally
            {
                if (output.Data != IntPtr.Zero) LocalFree(output.Data);
            }
        }
        catch (Exception ex) when (ex is OutOfMemoryException or DllNotFoundException or EntryPointNotFoundException)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            Free(inputBuffer);
            Free(entropyBuffer);
        }
    }

    private static IntPtr CopyToUnmanaged(byte[] data, out DataBlob blob)
    {
        blob = new DataBlob { Size = data.Length, Data = Marshal.AllocHGlobal(Math.Max(1, data.Length)) };
        Marshal.Copy(data, 0, blob.Data, data.Length);
        return blob.Data;
    }

    private static byte[] CopyFromUnmanaged(DataBlob blob)
    {
        if (blob.Data == IntPtr.Zero || blob.Size <= 0) return [];
        var result = new byte[blob.Size];
        Marshal.Copy(blob.Data, result, 0, blob.Size);
        return result;
    }

    private static void Free(IntPtr buffer)
    {
        if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob dataIn,
        string? description,
        ref DataBlob optionalEntropy,
        IntPtr reserved,
        IntPtr promptStruct,
        int flags,
        out DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob dataIn,
        IntPtr description,
        ref DataBlob optionalEntropy,
        IntPtr reserved,
        IntPtr promptStruct,
        int flags,
        out DataBlob dataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr handle);
}
