using System.Runtime.InteropServices;
using System.Text;

namespace SBModManager.Services;

/// <summary>
/// Protects sensitive strings (such as the Nexus API key) at rest using Windows DPAPI
/// (CryptProtectData / CryptUnprotectData, CurrentUser scope) with zero external NuGet packages.
/// Plaintext values from older config files are accepted on read and upgraded on the next save.
/// </summary>
public static class CredentialProtector
{
    private const string Prefix = "dpapi:";
    private const uint CryptProtectUiForbidden = 0x1;

    /// <summary>True when a stored key was encrypted on another user/machine and could not be decrypted.</summary>
    public static bool LastUnprotectFailed { get; private set; }

    public static string? Protect(string? plain)
    {
        if (string.IsNullOrWhiteSpace(plain)) return plain;
        if (plain.StartsWith(Prefix, StringComparison.Ordinal)) return plain;

        try
        {
            var bytes = Encoding.UTF8.GetBytes(plain);
            try
            {
                var cipher = CryptProtect(bytes);
                if (cipher is null)
                {
                    Log.Warn($"DPAPI 加密敏感配置失败（Win32 错误 {Marshal.GetLastWin32Error()}），回退原文保存。");
                    return plain;
                }
                return Prefix + Convert.ToBase64String(cipher);
            }
            finally
            {
                Array.Clear(bytes, 0, bytes.Length);
            }
        }
        catch (Exception ex)
        {
            Log.Warn("加密敏感配置失败，回退原文保存: " + ex.Message);
            return plain;
        }
    }

    public static string? Unprotect(string? stored)
    {
        LastUnprotectFailed = false;
        if (string.IsNullOrWhiteSpace(stored)) return stored;
        if (!stored.StartsWith(Prefix, StringComparison.Ordinal))
        {
            // Legacy plaintext config: keep working seamlessly.
            return stored;
        }

        try
        {
            var cipher = Convert.FromBase64String(stored[Prefix.Length..]);
            var plain = CryptUnprotect(cipher);
            if (plain is null)
            {
                LastUnprotectFailed = true;
                Log.Warn("解密 Nexus API Key 失败（可能更换了电脑或 Windows 账户），请重新填写 API Key。");
                return null;
            }
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception ex)
        {
            LastUnprotectFailed = true;
            Log.Warn("解密 Nexus API Key 失败，请重新填写 API Key: " + ex.Message);
            return null;
        }
    }

    private static byte[]? CryptProtect(byte[] plain)
    {
        var input = new DataBlob();
        var output = new DataBlob();
        try
        {
            input.cbData = plain.Length;
            input.pbData = Marshal.AllocHGlobal(plain.Length);
            Marshal.Copy(plain, 0, input.pbData, plain.Length);

            if (!CryptProtectData(ref input, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden, out output))
            {
                return null;
            }

            var result = new byte[output.cbData];
            Marshal.Copy(output.pbData, result, 0, output.cbData);
            return result;
        }
        finally
        {
            if (input.pbData != IntPtr.Zero)
            {
                ZeroMemory(input.pbData, input.cbData);
                Marshal.FreeHGlobal(input.pbData);
            }
            if (output.pbData != IntPtr.Zero) LocalFree(output.pbData);
        }
    }

    private static byte[]? CryptUnprotect(byte[] cipher)
    {
        var input = new DataBlob();
        var output = new DataBlob();
        try
        {
            input.cbData = cipher.Length;
            input.pbData = Marshal.AllocHGlobal(cipher.Length);
            Marshal.Copy(cipher, 0, input.pbData, cipher.Length);

            if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden, out output))
            {
                return null;
            }

            var result = new byte[output.cbData];
            Marshal.Copy(output.pbData, result, 0, output.cbData);
            return result;
        }
        finally
        {
            if (input.pbData != IntPtr.Zero) Marshal.FreeHGlobal(input.pbData);
            if (output.pbData != IntPtr.Zero)
            {
                ZeroMemory(output.pbData, output.cbData);
                LocalFree(output.pbData);
            }
        }
    }

    private static void ZeroMemory(IntPtr ptr, int length)
    {
        if (ptr == IntPtr.Zero || length <= 0) return;
        var zeros = new byte[Math.Min(length, 4096)];
        var offset = 0;
        while (offset < length)
        {
            var chunk = Math.Min(zeros.Length, length - offset);
            Marshal.Copy(zeros, 0, ptr + offset, chunk);
            offset += chunk;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
