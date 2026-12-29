using System;
using System.Numerics;
using System.Runtime.CompilerServices;

sealed class Store
{
    public int[] Ids;
    public int[] Data;
    public int Count;
    public long FlatBytes, PageBytes, FlatBitBytes, PageBitBytes, HierBytes;

    private readonly int salt;
    // 位置编码为下标加一，零初始化即缺失。
    private readonly int[] flat;
    private readonly int[][] pages;
    private readonly ulong[] bits;
    private readonly ulong[][] pageBits;
    private readonly ulong[] summary;

    public Store(int universe, int[] ids, int salt)
    {
        this.salt = salt;
        Ids = (int[])ids.Clone();
        Count = ids.Length;
        Data = new int[Count];
        flat = new int[universe];
        pages = new int[(universe + 255) >> 8][];
        bits = new ulong[(universe + 63) >> 6];
        pageBits = new ulong[pages.Length][];
        summary = new ulong[(pages.Length + 63) >> 6];

        int allocated = 0;
        for (int i = 0; i < Count; i++)
        {
            int id = ids[i];
            int page = id >> 8;
            if (pages[page] == null)
            {
                pages[page] = new int[256];
                pageBits[page] = new ulong[4];
                summary[page >> 6] |= 1UL << (page & 63);
                allocated++;
            }
            Data[i] = id ^ salt;
            flat[id] = pages[page][id & 255] = i + 1;
            ulong mask = 1UL << (id & 63);
            bits[id >> 6] |= mask;
            pageBits[page][(id >> 6) & 3] |= mask;
        }

        FlatBytes = flat.LongLength * sizeof(int);
        PageBytes = pages.LongLength * IntPtr.Size + allocated * 256L * sizeof(int);
        FlatBitBytes = FlatBytes + bits.LongLength * sizeof(ulong);
        PageBitBytes = PageBytes + pageBits.LongLength * IntPtr.Size + allocated * 4L * sizeof(ulong);
        HierBytes = PageBitBytes + summary.LongLength * sizeof(ulong);
    }

    public int Flat(int id) => flat[id] - 1;

    public int Page(int id)
    {
        int[] page = pages[id >> 8];
        return page == null ? -1 : page[id & 255] - 1;
    }

    internal int ScanUnits(int method) => method switch
    {
        0 or 1 => Count,
        2 => bits.Length,
        3 => pageBits.Length,
        4 => summary.Length,
        _ => throw new ArgumentOutOfRangeException(nameof(method))
    };

    public static long Query(int method, Store a, Store b, Store c, bool read) =>
        QueryRange(method, a, b, c, read, 0, a.ScanUnits(method));

    // [start, end) 按当前算法的扫描单位划分，页内命中由同一分区处理。
    internal static long QueryRange(int method, Store a, Store b, Store c, bool read, int start, int end)
    {
        long sum = 0;
        switch (method)
        {
            case 0:
                for (int i = start; i < end; i++)
                {
                    int id = a.Ids[i];
                    int j = b.Flat(id);
                    if (j < 0) continue;
                    int k = c.Flat(id);
                    if (k < 0) continue;
                    sum += read ? (long)a.Data[i] * b.Data[j] + c.Data[k] + id + 1 : id + 1L;
                }
                break;
            case 1:
                for (int i = start; i < end; i++)
                {
                    int id = a.Ids[i];
                    int j = b.Page(id);
                    if (j < 0) continue;
                    int k = c.Page(id);
                    if (k < 0) continue;
                    sum += read ? (long)a.Data[i] * b.Data[j] + c.Data[k] + id + 1 : id + 1L;
                }
                break;
            case 2:
                for (int w = start; w < end; w++)
                {
                    ulong hits = a.bits[w] & b.bits[w] & c.bits[w];
                    while (hits != 0)
                    {
                        int id = (w << 6) + BitOperations.TrailingZeroCount(hits);
                        sum += read ? (long)a.Data[a.Flat(id)] * b.Data[b.Flat(id)] + c.Data[c.Flat(id)] + id + 1 : id + 1L;
                        hits &= hits - 1;
                    }
                }
                break;
            case 3:
                for (int p = start; p < end; p++)
                {
                    if (a.pageBits[p] == null || b.pageBits[p] == null || c.pageBits[p] == null) continue;
                    sum += QueryPage(a, b, c, p, read);
                }
                break;
            case 4:
                for (int w = start; w < end; w++)
                {
                    ulong common = a.summary[w] & b.summary[w] & c.summary[w];
                    while (common != 0)
                    {
                        int p = (w << 6) + BitOperations.TrailingZeroCount(common);
                        sum += QueryPage(a, b, c, p, read);
                        common &= common - 1;
                    }
                }
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(method));
        }
        return sum;
    }

    private static long QueryPage(Store a, Store b, Store c, int p, bool read)
    {
        ulong[] x = a.pageBits[p], y = b.pageBits[p], z = c.pageBits[p];
        long sum = 0;
        for (int w = 0; w < 4; w++)
        {
            ulong hits = x[w] & y[w] & z[w];
            while (hits != 0)
            {
                int id = (p << 8) + (w << 6) + BitOperations.TrailingZeroCount(hits);
                sum += read ? (long)a.Data[a.Page(id)] * b.Data[b.Page(id)] + c.Data[c.Page(id)] + id + 1 : id + 1L;
                hits &= hits - 1;
            }
        }
        return sum;
    }

    // 替换 ID 必须位于已分配页。每次逆操作恢复原始 dense 顺序，暂空页保留。
    public long Mutate(int method, int[] replacements)
    {
        long sum = 0;
        int tail = Count - 1;
        bool paged = method == 1 || method >= 3;
        for (int i = 0; i < replacements.Length; i++)
        {
            int old = Ids[i];
            int next = replacements[i];
            SetPosition(paged, old, 0);
            if (i != tail)
            {
                Ids[i] = Ids[tail];
                Data[i] = Data[tail];
                SetPosition(paged, Ids[i], i + 1);
            }
            Ids[tail] = next;
            Data[tail] = next ^ salt;
            SetPosition(paged, next, tail + 1);
            if (method >= 2) ReplaceBit(method, old, next);
            sum += Ids[tail] + 1L;

            SetPosition(paged, next, 0);
            if (i != tail)
            {
                Ids[tail] = Ids[i];
                Data[tail] = Data[i];
                SetPosition(paged, Ids[tail], tail + 1);
            }
            Ids[i] = old;
            Data[i] = old ^ salt;
            SetPosition(paged, old, i + 1);
            if (method >= 2) ReplaceBit(method, next, old);
            sum += Ids[i] + 1L;
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetPosition(bool paged, int id, int encoded)
    {
        if (paged) pages[id >> 8][id & 255] = encoded;
        else flat[id] = encoded;
    }

    private void ReplaceBit(int method, int old, int next)
    {
        if (method == 2)
        {
            bits[old >> 6] &= ~(1UL << (old & 63));
            bits[next >> 6] |= 1UL << (next & 63);
            return;
        }

        int from = old >> 8, to = next >> 8;
        ulong[] source = pageBits[from];
        source[(old >> 6) & 3] &= ~(1UL << (old & 63));
        if (method == 4 && (source[0] | source[1] | source[2] | source[3]) == 0)
            summary[from >> 6] &= ~(1UL << (from & 63));
        pageBits[to][(next >> 6) & 3] |= 1UL << (next & 63);
        if (method == 4) summary[to >> 6] |= 1UL << (to & 63);
    }
}
