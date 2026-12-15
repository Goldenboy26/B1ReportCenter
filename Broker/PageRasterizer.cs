using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using Docnet.Core;
using Docnet.Core.Models;

namespace B1ReportSecurity.Broker
{
    // Crystal cannot export page images, so the preview is Crystal -> PDF (in memory) -> PNG pages. The PDF is never sent to the client.
    // LIBRARY CHOICE PENDING YOUR APPROVAL: Docnet.Core (PDFium wrapper). Check its licence and the exact API against the installed package.
    internal interface IPageRasterizer { List<byte[]> ToPng(byte[] pdf, int maxPages, double scale, out bool truncated); }

    internal sealed class DocnetRasterizer : IPageRasterizer
    {
        public List<byte[]> ToPng(byte[] pdf, int maxPages, double scale, out bool truncated)
        {
            var pages = new List<byte[]>(); truncated = false;
            using (var reader = DocLib.Instance.GetDocReader(pdf, new PageDimensions(scale)))
            {
                int total = reader.GetPageCount(), n = Math.Min(total, maxPages); truncated = total > n;
                for (int i = 0; i < n; i++)
                    using (var pr = reader.GetPageReader(i))
                    {
                        int w = pr.GetPageWidth(), h = pr.GetPageHeight(); byte[] raw = pr.GetImage();     // BGRA
                        using (var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb))
                        {
                            var bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                            Marshal.Copy(raw, 0, bd.Scan0, Math.Min(raw.Length, bd.Stride * h)); bmp.UnlockBits(bd);
                            using (var flat = new Bitmap(w, h, PixelFormat.Format24bppRgb))
                            using (var g = Graphics.FromImage(flat))
                            using (var ms = new MemoryStream())
                            { g.Clear(Color.White); g.DrawImage(bmp, 0, 0, w, h); flat.Save(ms, ImageFormat.Png); pages.Add(ms.ToArray()); }
                        }
                    }
            }
            return pages;
        }
    }
}
