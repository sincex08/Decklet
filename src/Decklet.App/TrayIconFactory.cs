using System.IO;

namespace Decklet.App;

/// <summary>托盘图标：纯像素计算生成 32x32 ICO（不依赖渲染栈），蓝底圆 + 白色闪电。</summary>
internal static class TrayIconFactory
{
    private const int Size = 32;

    // 闪电多边形（顺时针）
    private static readonly (double X, double Y)[] Bolt =
    [
        (18, 4), (10, 17), (15, 17), (13, 28), (22, 14), (16.5, 14), (21, 4)
    ];

    public static byte[] CreateIco()
    {
        var dib = BuildDib();
        var ico = new byte[22 + dib.Length];
        ico[2] = 1;                                   // ICONDIR.idType = icon
        ico[4] = 1;                                   // ICONDIR.idCount = 1
        ico[6] = Size;                                // width
        ico[7] = Size;                                // height
        ico[10] = 1;                                  // planes
        ico[12] = 32;                                 // bit count
        BitConverter.GetBytes((uint)dib.Length).CopyTo(ico, 14);
        BitConverter.GetBytes(22u).CopyTo(ico, 18);   // image offset
        dib.CopyTo(ico, 22);
        return ico;
    }

    private static byte[] BuildDib()
    {
        const int xorSize = Size * Size * 4;
        const int andSize = Size * 4;                 // 1bpp，32 位行对齐 → 每行 4 字节
        var dib = new byte[40 + xorSize + andSize];
        using var ms = new MemoryStream(dib);
        using var w = new BinaryWriter(ms);

        w.Write(40);          // biSize
        w.Write(Size);        // biWidth
        w.Write(Size * 2);    // biHeight（XOR + AND 两段）
        w.Write((short)1);    // biPlanes
        w.Write((short)32);   // biBitCount
        w.Write(0);           // biCompression = BI_RGB
        w.Write(0);           // biSizeImage
        w.Write(0); w.Write(0); w.Write(0); w.Write(0);

        // DIB 像素行自底向上；BGRA 顺序
        for (var y = Size - 1; y >= 0; y--)
        {
            for (var x = 0; x < Size; x++)
            {
                var dx = x + 0.5 - 15.5;
                var dy = y + 0.5 - 15.5;
                if (dx * dx + dy * dy > 14.5 * 14.5) { w.Write(0u); continue; }   // 圆外透明
                if (InPolygon(x + 0.5, y + 0.5)) w.Write(0xFFFFFFFFu);            // 闪电白
                else w.Write(0xFF5878F6u);                                        // 蓝 #5878F6（DIB 小端 BGRA：F6 78 58 FF）
            }
        }
        w.Write(new byte[andSize]);   // AND 掩码全 0，透明交给 alpha
        return dib;
    }

    /// <summary>射线法点在多边形内判定。</summary>
    private static bool InPolygon(double px, double py)
    {
        var inside = false;
        for (int i = 0, j = Bolt.Length - 1; i < Bolt.Length; j = i++)
        {
            var (xi, yi) = Bolt[i];
            var (xj, yj) = Bolt[j];
            if (yi > py != yj > py && px < (xj - xi) * (py - yi) / (yj - yi) + xi)
                inside = !inside;
        }
        return inside;
    }
}
