namespace Glacier.Formats.Encoding;

using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

#pragma warning disable SYSLIB5003, SYSLIB5004

/// <summary>
/// Native AOT-safe runtime hardware capability detection for .NET 10 columnar SIMD ISAs
/// across Armv9 (SVE/SVE2/AdvSimd64) and x86-64 (AVX2, AVX-512F, AVX10.1, AVX10.2).
/// </summary>
public static class FormatsSimdCapabilities
{
    /// <summary>Gets whether ARM64 AdvSimd64 instructions (e.g. 64-byte TBL) are supported.</summary>
    public static bool IsArmAdvSimd64Supported => AdvSimd.Arm64.IsSupported;

    /// <summary>Gets whether Armv9 SVE scalable vector instructions are supported.</summary>
    public static bool IsArmSveSupported => Sve.IsSupported;

    /// <summary>Gets whether Armv9 SVE2 instructions are supported.</summary>
    public static bool IsArmSve2Supported => Sve2.IsSupported;

    /// <summary>Gets whether x86 AVX2 instructions are supported.</summary>
    public static bool IsAvx2Supported => Avx2.IsSupported;

    /// <summary>Gets whether x86 AVX-512F instructions are supported.</summary>
    public static bool IsAvx512FSupported => Avx512F.IsSupported;

    /// <summary>Gets whether x86 AVX10.1 (256-bit) instructions are supported.</summary>
    public static bool IsAvx10v1Supported => Avx10v1.IsSupported;

    /// <summary>Gets whether x86 AVX10.2 (256-bit <c>VMINMAX</c>) instructions are supported.</summary>
    public static bool IsAvx10v2Supported => Avx10v2.IsSupported;

    /// <summary>
    /// Returns the runtime count of 32-bit lanes in an Arm SVE vector register,
    /// or <c>0</c> when SVE is unsupported on the current processor.
    /// </summary>
    /// <returns>Number of 32-bit elements per SVE register, or <c>0</c>.</returns>
    public static int GetSve32BitLaneCount()
    {
        if (!Sve.IsSupported)
        {
            return 0;
        }

        return (int)Sve.Count32BitElements(SveMaskPattern.All);
    }
}

#pragma warning restore SYSLIB5003, SYSLIB5004
