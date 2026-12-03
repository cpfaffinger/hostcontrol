using System.Security.Cryptography;
using System.Text;

namespace HostControl.Hub.Services;

public static class Secrets
{
    // No 0/O, 1/I/L: codes are typed by hand.
    private const string CodeAlphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";

    public static string NewCode(int length = 10) => RandomNumberGenerator.GetString(CodeAlphabet, length);

    public static string NormalizeCode(string code) =>
        new string(code.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();

    public static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

    public static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    public static string FormatCode(string code) => code.Length == 10 ? $"{code[..5]}-{code[5..]}" : code;
}
