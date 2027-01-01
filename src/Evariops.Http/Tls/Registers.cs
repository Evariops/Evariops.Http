using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using X86 = System.Runtime.Intrinsics.X86;

namespace Evariops.Http.Tls;

/// <summary>
/// The registers of the processor, where a library of cryptography leaves the last secret that it made: it cleans its memory, and not these. They get to the stack, where nobody cleans them: .NET puts those of parameters there
/// when what is called next is not compiled yet, or was called often enough to be made better, and the first ones when the call comes back while it collects its memory; and the system puts all of them there when it looks for what a
/// library calls.
/// </summary>
internal static class Registers
{
    private const int Under = 512, FarUnder = 16 * 1024; // .NET 10 and 11 put them within 200 bytes, whether the code is optimized or not

    [InlineArray(Under)]
    private struct Room
    {
        private byte _first;
    }

    [InlineArray(FarUnder)]
    private struct LargeRoom
    {
        private byte _first;
    }

    /// <summary>
    /// Whether AES leaves the keys of its last rounds there, which the first key can be found from: it does on arm64, and cleans them where x64 has instructions for it. To be asked before the call, for to ask may be a call too.
    /// </summary>
    public static bool HaveKeysOfAes => !X86.Aes.IsSupported;

    /// <summary>
    /// To be called by the very method that called the library, and before anything else is. It is the parameters that clean: they take all the registers that a parameter may be in, and whoever calls this has to
    /// write zeros there, however little its code is optimized. What is within cleans the stack, where .NET may have put them before.
    /// </summary>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)] // to be there at all, and never to be made better
    public static void Clean(double a = 0, double b = 0, double c = 0, double d = 0, double e = 0, double f = 0, double g = 0, double h = 0, nint i = 0, nint j = 0, nint k = 0, nint l = 0, nint m = 0, nint n = 0, nint o = 0, nint p = 0)
    {
        if (OperatingSystem.IsWindows())
            CleanNumbers(0, 0, 0, 0); // on x64, it has four registers for the first four parameters, of either kind and not of both
        Unsafe.SkipInit(out Room room);
        CryptographicOperations.ZeroMemory(room); // which is never left out, as what nobody reads may be
    }

    /// <summary>The same behind a call of .NET, which has made others before it came back: they may have put them far below.</summary>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    public static void CleanFar(double a = 0, double b = 0, double c = 0, double d = 0, double e = 0, double f = 0, double g = 0, double h = 0, nint i = 0, nint j = 0, nint k = 0, nint l = 0, nint m = 0, nint n = 0, nint o = 0, nint p = 0)
    {
        if (OperatingSystem.IsWindows())
            CleanNumbers(0, 0, 0, 0);
        Unsafe.SkipInit(out LargeRoom room);
        CryptographicOperations.ZeroMemory(room);
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void CleanNumbers(nint a, nint b, nint c, nint d)
    {
    }
}
