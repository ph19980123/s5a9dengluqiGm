// v1.8：本机「记住密码」不再裸存明文 —— 用 Windows DPAPI（CurrentUser 范围 + 固定熵）加密。
// 不引任何 NuGet：直接 P/Invoke crypt32!CryptProtectData / CryptUnprotectData。
// 落盘格式：dpapi:v1:<base64>；读到没有前缀的历史明文值时按明文使用，并在下次保存时自动加密。
using System.Runtime.InteropServices;
using System.Text;

internal static class DpapiSecret
{
    private const string Prefix = "dpapi:v1:";
    private const int CryptProtectUiForbidden = 0x1;
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("S5A9Launcher|s5a9-launcher-ui.json|password|v1");

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(ref Blob pDataIn, string? szDataDescr, ref Blob pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out Blob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(ref Blob pDataIn, IntPtr ppszDataDescr, ref Blob pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out Blob pDataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    public static bool IsProtected(string? value) =>
        value is not null && value.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>加密成 dpapi:v1:&lt;base64&gt;。加密失败时退回明文（宁可明文也别让玩家登不上），由调用方决定是否提示。</summary>
    public static string Protect(string plain)
    {
        if (string.IsNullOrEmpty(plain)) return "";
        try
        {
            var blob = Run(protect: true, Encoding.UTF8.GetBytes(plain));
            return Prefix + Convert.ToBase64String(blob);
        }
        catch
        {
            return plain;
        }
    }

    /// <summary>解密；历史明文原样返回；解不开（换用户/换机器）返回空串（等于没记住）。</summary>
    public static string Unprotect(string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return "";
        if (!IsProtected(stored)) return stored;
        try
        {
            var body = Convert.FromBase64String(stored.Substring(Prefix.Length));
            return Encoding.UTF8.GetString(Run(protect: false, body));
        }
        catch
        {
            return "";
        }
    }

    private static byte[] Run(bool protect, byte[] data)
    {
        var dataPtr = Marshal.AllocHGlobal(data.Length);
        var entropyPtr = Marshal.AllocHGlobal(Entropy.Length);
        try
        {
            Marshal.Copy(data, 0, dataPtr, data.Length);
            Marshal.Copy(Entropy, 0, entropyPtr, Entropy.Length);
            var inBlob = new Blob { cbData = data.Length, pbData = dataPtr };
            var entropyBlob = new Blob { cbData = Entropy.Length, pbData = entropyPtr };

            Blob outBlob;
            bool ok = protect
                ? CryptProtectData(ref inBlob, "S5A9Launcher password", ref entropyBlob, IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden, out outBlob)
                : CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entropyBlob, IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden, out outBlob);
            if (!ok) throw new InvalidOperationException("DPAPI 调用失败，Win32Error=" + Marshal.GetLastWin32Error());
            try
            {
                var result = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
                return result;
            }
            finally
            {
                if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(dataPtr);
            Marshal.FreeHGlobal(entropyPtr);
        }
    }
}
