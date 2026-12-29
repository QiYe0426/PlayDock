using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.IO;
class IconMaker {
    [STAThread]
    static void Main(string[] args) {
        int[] sizes = {16,24,32,48,64,128,256};
        using (var writer = new BinaryWriter(File.Create(args[0]))) {
            writer.Write((ushort)0); writer.Write((ushort)1); writer.Write((ushort)sizes.Length);
            int offset=6+16*sizes.Length;
            foreach(int n in sizes) {
                var shape=new DrawingVisual();
                using(var ctx=shape.RenderOpen()){
                    ctx.PushTransform(new ScaleTransform(n/36.0,n/36.0));
                    ctx.DrawGeometry(new SolidColorBrush(Color.FromRgb(197,250,102)),null,
                        Geometry.Parse("M2,8 Q2,1 9,1 L26,1 Q33,1 33,8 L33,21 Q33,29 26,29 L12,29 L4,35 L4,26 Q2,24 2,21Z"));
                    ctx.DrawGeometry(new SolidColorBrush(Color.FromRgb(21,26,29)),null,Geometry.Parse("M13,8 L25,15 L13,22Z"));
                    ctx.Pop();
                }
                var bitmap=new RenderTargetBitmap(n,n,96,96,PixelFormats.Pbgra32);bitmap.Render(shape);
                var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(bitmap));
                var bytes=new MemoryStream();png.Save(bytes);
                writer.Write((byte)n);writer.Write((byte)n);writer.Write((ushort)0);
                writer.Write((ushort)1);writer.Write((ushort)32);writer.Write((int)bytes.Length);writer.Write(offset);
                long position=writer.BaseStream.Position;
                writer.BaseStream.Seek(offset,SeekOrigin.Begin);writer.Write(bytes.ToArray());
                writer.BaseStream.Seek(position,SeekOrigin.Begin);
                offset+=(int)bytes.Length;
            }
        }
    }
}
