using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace SparseJoin;

/// <summary>使用 AVX-512F 读取快照块中的三列整数及实体编号。</summary>
public static class Int32Wide
{
    /// <summary>
    /// 逐行累加 (long)x * y + z + id + 1，按 64 位回绕。
    /// 不支持 AVX-512F 时复用 <see cref="Int32Kernels.Checksum"/> 的 AVX2 或标量路径。
    /// </summary>
    public static long Checksum(Block block, Column<int> x, Column<int> y, Column<int> z)
    {
        if (!Avx512F.IsSupported) return Int32Kernels.Checksum(block, x, y, z);

        ArgumentNullException.ThrowIfNull(block);
        var xs = block.Read(x);
        var ys = block.Read(y);
        var zs = block.Read(z);
        bool implicitIds = block.Rows.IsImplicit;
        int start = block.Rows.Start;
        var ids = implicitIds ? default : block.Ids;
        int count = block.Count;
        int i = 0;
        long sum = 0;
        if (count >= 16)
        {
            Vector512<long> even = Vector512<long>.Zero, odd = Vector512<long>.Zero;
            Vector512<long> zLo = Vector512<long>.Zero, zHi = Vector512<long>.Zero;
            Vector512<long> idLo = Vector512<long>.Zero, idHi = Vector512<long>.Zero;
            var next = implicitIds
                ? Vector512.Create((long)start) + Vector512.Create(0L, 1L, 2L, 3L, 4L, 5L, 6L, 7L)
                : Vector512<long>.Zero;
            for (; i <= count - 16; i += 16)
            {
                var vx = Vector512.LoadUnsafe(ref MemoryMarshal.GetReference(xs), (nuint)i);
                var vy = Vector512.LoadUnsafe(ref MemoryMarshal.GetReference(ys), (nuint)i);
                // VPMULDQ 只取每对 int 的低半部，右移后保留奇数项的完整有符号位型。
                even += Avx512F.Multiply(vx, vy);
                odd += Avx512F.Multiply(Avx512F.ShiftRightLogical(vx.AsUInt64(), 32).AsInt32(),
                                        Avx512F.ShiftRightLogical(vy.AsUInt64(), 32).AsInt32());
                // 先符号扩展再独立累加，避免在 32 位通道中溢出。
                zLo += Avx512F.ConvertToVector512Int64(Vector256.LoadUnsafe(ref MemoryMarshal.GetReference(zs), (nuint)i));
                zHi += Avx512F.ConvertToVector512Int64(Vector256.LoadUnsafe(ref MemoryMarshal.GetReference(zs), (nuint)(i + 8)));
                if (implicitIds)
                {
                    idLo += next;
                    idHi += next + Vector512.Create(8L);
                    next += Vector512.Create(16L);
                }
                else
                {
                    idLo += Avx512F.ConvertToVector512Int64(Vector256.LoadUnsafe(ref MemoryMarshal.GetReference(ids), (nuint)i));
                    idHi += Avx512F.ConvertToVector512Int64(Vector256.LoadUnsafe(ref MemoryMarshal.GetReference(ids), (nuint)(i + 8)));
                }
            }
            sum = unchecked(Vector512.Sum((even + odd) + ((zLo + zHi) + (idLo + idHi))) + i);
        }
        for (; i < count; i++)
        {
            int id = implicitIds ? start + i : ids[i];
            sum = unchecked(sum + (long)xs[i] * ys[i] + zs[i] + id + 1);
        }
        // 向量和尾行均按连续编号累加，缺口后的每行只补一次偏移。
        return unchecked(sum + (count - block.Rows.Gap));
    }
}
