// Original illustrations rendered offline for the reading pages. Keep the
// top edge clear so all three views meet the native title bar without a seam.
using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace BayArt
{
    public sealed class ReadingScenes
    {
        const int W = 1440, H = 800;
        readonly bool dark;
        readonly DrawingContext pen;
        readonly Random random = new Random(807);

        ReadingScenes(bool night, DrawingContext context)
        {
            dark = night;
            pen = context;
        }

        static Color C(int hex, double alpha)
        {
            return Color.FromArgb((byte)Math.Round(255 * Math.Max(0, Math.Min(1, alpha))),
                (byte)(hex >> 16), (byte)(hex >> 8), (byte)hex);
        }

        static SolidColorBrush Ink(int hex, double opacity)
        {
            return new SolidColorBrush(C(hex, opacity));
        }

        static LinearGradientBrush Wash(double x, double y, double endX, double endY, params double[] stops)
        {
            var b = new LinearGradientBrush { StartPoint = new Point(x, y), EndPoint = new Point(endX, endY) };
            for (int i = 0; i < stops.Length; i += 3)
                b.GradientStops.Add(new GradientStop(C((int)stops[i + 1], stops[i + 2]), stops[i]));
            return b;
        }

        void Tint(Brush brush) { pen.DrawRectangle(brush, null, new Rect(0, 0, W, H)); }
        void Box(double x, double y, double w, double h, int color, double a)
        {
            pen.DrawRectangle(Ink(color, a), null, new Rect(x, y, w, h));
        }
        void Glow(double x, double y, double rx, double ry, int color, double a)
        {
            var b = new RadialGradientBrush(C(color, a), C(color, 0));
            b.GradientStops.Add(new GradientStop(C(color, a * .54), .43));
            b.GradientStops.Add(new GradientStop(C(color, a * .11), .79));
            pen.DrawEllipse(b, null, new Point(x, y), rx, ry);
        }
        void Oval(double x, double y, double w, double h, int color, double a)
        {
            pen.DrawEllipse(Ink(color, a), null, new Point(x, y), w, h);
        }
        void Fill(string path, int color, double alpha)
        {
            pen.DrawGeometry(Ink(color, alpha), null, Geometry.Parse(path));
        }
        void Stroke(string path, int color, double width, double alpha, DashStyle dashes = null)
        {
            var p = new Pen(Ink(color, alpha), width);
            if (dashes != null) p.DashStyle = dashes;
            pen.DrawGeometry(null, p, Geometry.Parse(path));
        }
        void Line(double x, double y, double tx, double ty, int color, double width, double alpha)
        {
            pen.DrawLine(new Pen(Ink(color, alpha), width), new Point(x, y), new Point(tx, ty));
        }
        void Ring(double x, double y, double r, int color, double width, double alpha)
        {
            pen.DrawEllipse(null, new Pen(Ink(color, alpha), width), new Point(x, y), r, r);
        }
        void At(double x, double y, double scale = 1, double tilt = 0)
        {
            var m = Matrix.Identity;
            m.Scale(scale, scale);
            m.Rotate(tilt);
            m.Translate(x, y);
            pen.PushTransform(new MatrixTransform(m));
        }
        double Rand() { return random.NextDouble(); }

        public static void Render(string folder)
        {
            var rose = new DrawingVisual();
            using (var context = rose.RenderOpen())
            {
                var scene = new ReadingScenes(true, context);
                scene.Compass(0xFFFFFF, 0xFFFFFF);
            }
            Save(rose, folder, "Compass.png", 216, 216);

            foreach (var name in new[] { "Chart", "Shipyard", "Beacon", "Lantern" })
                foreach (bool night in new[] { false, true })
                {
                    var visual = new DrawingVisual();
                    using (var context = visual.RenderOpen())
                    {
                        var scene = new ReadingScenes(night, context);
                        if (name == "Chart") scene.Chart();
                        if (name == "Shipyard")
                        {
                            // The frieze is anchored at the top centre. Fade into the
                            // underlying gradient on either side and below the cranes.
                            // Off-canvas glows must not shift the visible harbour.
                            var mist = Wash(0, 0, 0, 192, 0, 0, 0, .08, 0, 1, .61, 0, 1, .89, 0, 0);
                            var edge = Wash(0, 0, W, 0, .30, 0, 0, .52, 0, 1, .75, 0, 1, .89, 0, 0);
                            mist.MappingMode = edge.MappingMode = BrushMappingMode.Absolute;
                            context.PushOpacityMask(mist);
                            context.PushOpacityMask(edge);
                            scene.Shipyard();
                            context.Pop();
                            context.Pop();
                        }
                        if (name == "Beacon") scene.Beacon();
                        if (name == "Lantern") scene.Lantern();
                        if (name == "Chart" || name == "Beacon")
                        {
                            int top = night ? 0x241F49 : 0xBBDCF7;
                            scene.Tint(Wash(0, 0, 0, 1, 0, top, 1, .024, top, .36, .088, top, 0));
                        }
                    }
                    int width = name == "Lantern" ? 835 : W;
                    int height = name == "Shipyard" ? 192 : name == "Lantern" ? 400 : H;
                    Save(visual, folder, name + (night ? "Dusk.png" : "Dawn.png"), width, height);
                }
        }

        static void Save(DrawingVisual visual, string folder, string file, int width, int height)
        {
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = File.Create(Path.Combine(folder, file))) encoder.Save(stream);
        }

        // Survey plate. The contour bands and channel are purely decorative;
        // keep coordinates, legends and sample values in the actual database.
        void Chart()
        {
            int contour = dark ? 0xFFAE92 : 0x2C648C;
            int amber = dark ? 0xFFE5A4 : 0xA44637;
            int reef = dark ? 0xCF6177 : 0x609CDB;
            Tint(dark
                ? Wash(0, 0, 0, 1, 0, 0x241F49, 1, .23, 0x332142, 1, .74, 0x1F1B37, 1, 1, 0x24203E, 1)
                : Wash(0, 0, 0, 1, 0, 0xBBDCF7, 1, .35, 0xDCE7FC, 1, .75, 0xF7D7CB, 1, 1, 0xDBECF7, 1));
            Glow(991, 25, 575, 201, dark ? 0xE85B59 : 0xFFCF8B, dark ? .37 : .44);
            // Low sun behind the islands. Keep the western navigation in shade.
            Glow(1186, 80, 317, 146, dark ? 0xFFAD4D : 0xFFAC8D, dark ? .46 : .56);
            Glow(80, 623, 318, 294, dark ? 0xC6446C : 0xFFAD74, .30);
            Glow(341, 781, 370, 220, dark ? 0xF37C59 : 0xFFBEB1, .22);
            // Orthographic survey grid in the water, with registration crosses.
            for (int j = 0; j <= 8; j++)
            {
                int y = 53 + j * 108;
                Line(0, y, W, y, contour, .8, .082);
                for (int i = 0; i < 14; i++)
                {
                    int x = 45 + 108 * i;
                    if (j == 0) Line(x, 0, x, H, contour, .8, .082);
                    Line(x - 3, y, x + 3, y, contour, 1, .20);
                    Line(x, y - 3, x, y + 3, contour, 1, .20);
                }
            }
            // The outlying keys sit on the edge of a sloping seabed. Bathymetric
            // contours become more closely spaced at the steep inner shore.
            const string coast = "M-46 -131 C-39 -105 -62 -86 -51 -65 Q-56 -48 -87 -53 L-124 -39 Q-155 -30 -166 -8 C-179 17 -220 8 -235 25 Q-250 40 -284 31 Q-301 25 -314 42 C-344 64 -375 40 -409 57 L-431 70 L-418 80 L-359 71 Q-336 68 -320 83 L-294 75 L-258 83 C-243 91 -280 104 -259 116 Q-241 127 -234 117 L-206 116 L-163 94 Q-123 82 -113 61 L-95 48 L-77 49 L-64 38 L-68 25 L-31 12 L-22 31 Q-23 49 -45 72 L-66 91 L-76 132 L-59 143 L-47 125 L-30 123 L-18 99 L23 103 L97 103 L97 -131Z";
            const string isle = "M-14 3 L-13 -6 L-7 -10 L20 -12 Q27 -8 17 -3 L5 1 L-2 8 L-14 9Z";
            At(1463, 19, 1.13, 3);
            Shelf(coast, contour, reef);
            At(-500, 73, 1.18, -20);
            Shelf(isle, contour, reef);
            pen.Pop();
            At(-551, 83, .57, -6);
            Fill(isle, reef, .43);
            pen.Pop();
            At(-83, 174, .79, 113);
            Shelf(isle, contour, reef);
            pen.Pop();
            pen.Pop();
            At(-177, 812, .94, 181);
            pen.PushOpacity(.55);
            Shelf(coast, contour, reef);
            pen.Pop();
            pen.Pop();
            At(1420, 742, .85, 70);
            Shelf(coast, contour, reef);
            pen.Pop();

            // A routed sounding line across the open header, interrupted by small bearings.
            var dash = new DashStyle(new double[] { 5.0, 5.0 }, 1);
            Stroke("M630 -41 C653 17 664 59 727 78 Q786 101 835 66 Q898 20 966 33 C1022 42 1031 106 1111 98 L1279 162", amber, 1.65, .64, dash);
            foreach (var pt in new[] { new Point(727, 78), new Point(966, 33), new Point(1111, 98) })
            {
                Ring(pt.X, pt.Y, 5.8, amber, 1.15, .63);
                Oval(pt.X, pt.Y, 2.4, 2.4, amber, .76);
            }
            At(835, 66, 1.05, -33);
            Fill("M-11 -7L13 0L-11 7L-6 0Z", amber, .88);
            Stroke("M-6 0H10", contour, 1, .53);
            pen.Pop();
            Stroke("M-15 441L100 515L282 480L450 572L655 704L922 856", contour, 1.5, .19, dash);
            Stroke("M-15 680L127 618L279 382L511 335", contour, 1, .22);
            // Leave the data timestamp and bottom caption on clear paper.
            int paper = dark ? 0x211D38 : 0xDBECF7;
            Tint(Wash(0, 0, 0, 1, .80, paper, 0, .904, paper, .19, .95, paper, .80, 1, paper, .70));
        }

        // Draw the rose separately. It is square at every aspect ratio and
        // only appears when the database navigation has space below its tabs.
        void Compass(int contour, int amber)
        {
            At(108, 108, 1, 16);
            foreach (double r in new[] { 45, 65, 73, 76, 94 }) Ring(0, 0, r, contour, .95, r == 76 ? .42 : .23);
            for (int i = 0; i < 120; i++)
            {
                pen.PushTransform(new RotateTransform(i * 3));
                Line(0, -73, 0, -(i % 10 == 0 ? 59 : i % 5 == 0 ? 64 : 69), contour, i % 5 == 0 ? 1.4 : .9, .40);
                pen.Pop();
            }
            for (int i = 0; i < 8; i++)
            {
                At(0, 0, i % 2 == 0 ? 1 : .62, i * 45);
                Fill("M0 -67 L11 -12 L0 0Z", i == 0 ? amber : contour, .56);
                Stroke("M0 0 L-11 -12 L0 -67 L11 -12Z M0 -67V0", contour, 1.2, .52);
                Line(0, -78, 0, -101, contour, 1, .46);
                pen.Pop();
            }
            Ring(0, 0, 10, amber, 1.8, .76);
            Oval(0, 0, 4, 4, amber, .72);
            pen.Pop();
        }

        void Shelf(string coast, int line, int fill)
        {
            var shape = Geometry.Parse(coast);
            for (int i = 7; i > 0; i--)
            {
                double width = 6 * i + 2.4 * i * i;
                // Contours are the outer edge of a widening pen.
                var halo = new Pen(Brushes.White, width) { LineJoin = PenLineJoin.Round };
                var shore = Geometry.Combine(shape, shape.GetWidenedPathGeometry(halo),
                    GeometryCombineMode.Union, null, .25, ToleranceType.Absolute);
                pen.DrawGeometry(Ink(fill, .036), new Pen(Ink(line, .32 - .019 * i), 1.08), shore);
            }
            pen.DrawGeometry(Ink(fill, .21), new Pen(Ink(line, .44), 1.35), shape);
        }

        // The workshop looks along a working quay. A truss, trolley, lift
        // cables and suspended box form one silhouette above the gallery.
        void Shipyard()
        {
            int steel = dark ? 0x1A1430 : 0x244C78;
            int sun = dark ? 0xFFDA83 : 0xFFF0B7;
            int peach = dark ? 0xFF714E : 0xFF955F;
            int smoke = dark ? 0xED7197 : 0xFCC3BD;
            Tint(dark
                ? Wash(0, 0, 0, 1, 0, 0x241F49, 1, .18, 0x793354, 1, .36, 0x432141, 1, .67, 0x261D3D, 1, 1, 0x1B1935, 1)
                : Wash(0, 0, 0, 1, 0, 0xBBDCF7, 1, .16, 0xFAB2AA, 1, .34, 0xFFDCAC, 1, .67, 0xDCE5F8, 1, 1, 0xBFDDF5, 1));
            Glow(480, 143, 577, 287, dark ? 0xE04970 : 0xFF8DA2, dark ? .23 : .21);
            Glow(979, 89, 393, 151, peach, dark ? .74 : .64);
            At(58, -3, .86);
            Glow(975, 93, 174, 142, sun, .49);
            Glow(1373, 231, 334, 204, dark ? 0xE77660 : 0x85C5FB, .27);
            Oval(951, 89, 44, 44, sun, .76);
            Glow(955, 98, 91, 65, sun, .59);
            Streaks(979, 86, 349, 47, smoke, 83);
            Stroke("M713 116 Q787 110 849 110 T1029 100 M855 101 L944 97 M887 85 L1003 83", sun, 2, .50);
            // A second pier in warm haze. Buildings get shorter away from the harbour mouth.
            for (int i = 0; i < 67; i++)
            {
                double x = 594 + 13.5 * i;
                double height = 6 + Rand() * 35 * (.28 + Math.Abs(x - 940) / 550);
                double y = 138 - height + 3 * Math.Sin(x * .018);
                double alpha = .06 + Rand() * .15;
                Box(x, y, 8 + Rand() * 30, 158 - y, steel, alpha);
                if (i % 5 == 0)
                {
                    Box(x + 3, y - 6, 3.5, 6, steel, alpha);
                    Box(x + 4, y - 21, 1.15, 15, steel, alpha);
                }
            }
            At(820, 144, .46);
            Crane(steel, peach, .29);
            pen.Pop();
            At(1272, 159, .58);
            Crane(steel, sun, .42);
            pen.Pop();
            At(1121, 154, 1);
            Crane(steel, sun, dark ? .86 : .61);
            pen.Pop();
            At(1453, 157, .52);
            Crane(steel, peach, .48);
            pen.Pop();
            for (int i = 0; i < 22; i++)
            {
                double x = 640 + 38 * i;
                double y = 147 - 10 * Math.Floor(Rand() * 4);
                for (double v = y; v <= 154; v += 10)
                {
                    Box(x, v, 36, 9, steel, .27 + Rand() * .26);
                    Line(x, v, x + 36, v, sun, 1, .27);
                    for (int j = 1; j < 12; j++) Line(x + j * 3, v + 1, x + j * 3, v + 8, steel, 1, .14);
                }
            }
            // The freighter is almost lost in a strip of fog behind the search field.
            Fill("M667 140H703V136H748V141H921L937 134H967L952 155H699L689 153Z", steel, .53);
            Fill("M712 121H718V107H720V121H735V129H741V137H709V125H703V121Z", steel, .41);
            for (int x = 711; x < 734; x += 4) Box(x, 123, 2.7, 1.5, sun, .75);
            for (int j = 0; j < 27; j++)
            {
                double x = 618 + 32 * j;
                Glow(x, 148, 12, 7, peach, .4);
                Oval(x, 148, 1.6, 1.1, sun, .9);
            }
            Streaks(940, 166, 436, 19, sun, 180);
            pen.Pop();
            // Fade behind the search and filters. Keep printed detail off the left navigation.
            int side = dark ? 0x402044 : 0xCADDF7;
            Tint(Wash(0, 0, 1, 0, 0, side, .89, .39, side, .81, .56, side, 0, .73, side, 0, .809, side, .84, .90, side, .94, 1, side, .77));
            int wall = dark ? 0x442343 : 0xFFDDC9;
            Tint(Wash(0, 0, 0, 1, .092, wall, 0, .154, wall, .53, .175, wall, .94, .34, wall, .84, .58, wall, 0));
            Glow(14, 355, 137, 525, smoke, .11);
            Glow(1389, 441, 205, 441, peach, dark ? .075 : .14);
        }

        void Crane(int steel, int light, double opacity)
        {
            pen.PushOpacity(opacity);
            // Outer feet, sill beam and the short counterweighted rear girder.
            Fill("M-60 0L-36 -95H-29L-51 0Z M-36 -94L-10 0H-19L-40 -94Z M24 0L34 -93H40L33 0Z M38 -95L73 0H64L31 -94Z", steel, 1);
            Box(-44, -88, 91, 6, steel, 1);
            Box(-60, -6, 45, 6, steel, 1);
            Box(24, -6, 52, 6, steel, 1);
            Fill("M-39 -95L-9 -135H-3L22 -95H17L-6 -129L-34 -95Z M-9 -137H-4V-125H-9Z", steel, 1);
            Box(-185, -98, 272, 4.8, steel, 1);
            Line(-185, -104, 87, -104, steel, 1.5, 1);
            for (int j = 0; j < 26; j++)
            {
                double x = -185 + j * 10.4;
                Line(x, -98, x + 5.2, -104, steel, 1, .93);
                Line(x + 5.2, -104, x + 10.4, -98, steel, 1, .93);
            }
            Stroke("M-181 -103L-7 -135L80 -104 M-124 -104L-7 -135L30 -104 M-27 -83L29 -35H-40L27 -83 M-28 -51H33 M-39 -93L14 -68L39 -93", steel, 1.65, .93);
            Stroke("M-15 -133H0V-141H-15Z M-49 -93V-79H-34 M41 -93V-77H58 M49 -98V-105H86", steel, 1, .9);
            Line(-183, -104, 84, -104, light, 1, .62);
            Box(55, -95, 33, 14, steel, 1);
            Box(-55, -94, 13, 15, steel, 1);
            Box(-53, -92, 7, 5, light, .68);
            // Hoist. The cables pass through the same trolley and spreader bar.
            Box(-133, -97, 24, 9, steel, 1);
            Stroke("M-131 -93V-58 M-111 -93V-58 M-128 -93L-112 -58 M-114 -93L-130 -58", steel, 1.1, .95);
            Box(-139, -59, 36, 3, steel, 1);
            Box(-143, -55, 44, 16, steel, 1);
            Line(-142, -54, -99, -54, light, 1, .65);
            for (int j = 0; j < 12; j++) Line(-141 + j * 3.5, -52, -141 + j * 3.5, -41, light, 1, .21);
            foreach (var lamp in new[] { new Point(-7, -140), new Point(-185, -103), new Point(87, -103), new Point(-137, -88) })
            {
                Glow(lamp.X, lamp.Y, 10, 9, light, .60);
                Oval(lamp.X, lamp.Y, 1.55, 1.55, light, 1);
            }
            pen.Pop();
        }

        void Streaks(double x, double y, double width, double h, int color, int count)
        {
            for (int i = 0; i < count; i++)
            {
                double u = 2 * Rand() - 1;
                double dy = (Rand() + Rand() - 1) * h;
                double rx = (4 + Rand() * width * .29) * (1 - .7 * Math.Abs(u));
                Oval(x + u * width, y + dy - 3 * u, rx, .25 + Rand() * 1.7, color, .02 + .12 * Rand());
            }
        }

        // This plate is bottom-right aligned within the rock shelf on resize.
        void Lantern()
        {
            int hill = dark ? 0x322344 : 0x647EAE;
            int rock = dark ? 0x15132D : 0x294F78;
            int day = dark ? 0xFFAB51 : 0xFFEA95;
            int light = dark ? 0xFFE7A8 : 0xFFF6D3;
            At(-605, -320);
            // The lantern scatters into two edges of the same volume of air.
            var beam = Wash(0, 0, 1, 0, 0, light, 0, .63, light, dark ? .03 : .08, .875, light, dark ? .068 : .17, 1, light, .53);
            pen.DrawGeometry(beam, null, Geometry.Parse("M1376 533L559 334L560 568L1376 541Z"));
            pen.DrawGeometry(beam, null, Geometry.Parse("M1376 535L774 449L774 521L1376 539Z"));
            Glow(1384, 546, 123, 121, day, dark ? .48 : .47);

            At(1372, 718, .95);
            // Tapered masonry, stair windows, gallery, lantern and weather vane.
            Fill("M-27 2L-11 -174H11L27 2Z", rock, .90);
            Fill("M-27 2L-11 -174H-1L-8 2Z", dark ? 0xCE8079 : 0xFFEDD2, .82);
            Fill("M-8 2L-1 -174H5L8 2Z", dark ? 0x784569 : 0xADBFDC, .78);
            Fill("M-17 -111L-15 -137H14L17 -111Z M-23 -47L-20 -73H20L23 -47Z", dark ? 0x662B53 : 0xBA637B, .67);
            Fill("M-21 -182H21L12 -170H-12Z M-18 -204L0 -216L18 -204Z", rock, .95);
            Box(-22, -183, 44, 3, rock, 1);
            Box(-14, -205, 28, 22, rock, .84);
            Box(-12, -202, 24, 16, light, .94);
            for (int k = -12; k <= 12; k += 8) Line(k, -202, k, -185, rock, 1.5, .86);
            for (int k = -21; k <= 21; k += 7) Line(k, -192, k, -182, rock, 1.12, .95);
            Line(-21, -192, 21, -192, rock, 1.4, .95);
            Line(-18, -205, 18, -205, rock, 2, .96);
            Line(0, -215, 0, -233, rock, 1.7, .9);
            Oval(0, -217, 3, 3, rock, .95);
            Stroke("M-12 -170L-25 -22 M-12 -166H11 M-1 -233L9 -229L0 -227", rock, 1.5, .83);
            for (int k = 0; k < 4; k++) Box(-4, -155 + 34 * k, 4, 8, k % 2 == 0 ? light : rock, .88);
            Glow(-4, -194, 41, 41, day, .84);
            Glow(-4, -194, 16, 14, light, .97);
            Oval(-4, -194, 5, 5, light, .92);
            Fill("M-110 -1V-22H-40V-1Z M-94 -29V-39H-88V-29Z", rock, .92);
            Fill("M-115 -20L-104 -32H-66L-54 -20Z M-65 -20L-49 -36L-33 -20Z", hill, .92);
            Box(-58, -20, 20, 20, rock, .84);
            for (int x = -105; x < -45; x += 14) Box(x, -16, 5, 7, light, .83);
            pen.Pop();
            pen.Pop();
        }

        // A lamp on the headland frames the right margin of Settings. Keep
        // the centre quiet, including the rows below the search control.
        void Beacon()
        {
            int hill = dark ? 0x322344 : 0x647EAE;
            int rock = dark ? 0x15132D : 0x294F78;
            int rose = dark ? 0xFA545E : 0xFF9386;
            int day = dark ? 0xFFAB51 : 0xFFEA95;
            int light = dark ? 0xFFE7A8 : 0xFFF6D3;
            Tint(dark
                ? Wash(0, 0, 0, 1, 0, 0x241F49, 1, .32, 0x282043, 1, .64, 0x402044, 1, .81, 0x672C50, 1, 1, 0x171935, 1)
                : Wash(0, 0, 0, 1, 0, 0xBBDCF7, 1, .30, 0xC6E3FE, 1, .60, 0xF8D5E1, 1, .81, 0xFFCD98, 1, 1, 0x81BADF, 1));
            Glow(723, 56, 636, 189, dark ? 0xAA527F : 0xFFEECC, .25);
            Glow(55, 553, dark ? 287 : 383, 300, rose, dark ? .41 : .37);
            Glow(dark ? 27 : 74, 635, dark ? 197 : 280, 99, day, dark ? .56 : .73);
            Glow(1368, 589, 330, 284, rose, dark ? .40 : .24);
            Glow(1434, 649, 204, 98, day, dark ? .40 : .51);
            Streaks(dark ? 34 : 100, 597, dark ? 177 : 280, 127, day, 51);
            Streaks(1351, 601, 321, 80, day, 35);

            pen.PushTransform(new TranslateTransform(0, 67));
            // Successive promontories and the gap between them make the channel.
            Fill("M-15 522 L36 554L57 558L71 571L119 575L150 584L213 594L228 601L286 608L304 618L386 621L454 633L537 629L596 640H-15Z", hill, .24);
            Fill("M-4 571L28 584L49 587L70 602L116 609L146 630L272 636L316 643L-4 649Z", hill, .41);
            Fill("M1442 546L1404 562L1366 565L1327 583L1250 592L1198 610L1158 612L1091 625L1031 627L918 644H1442Z", hill, .27);
            pen.DrawRectangle(Wash(0, 0, 0, 1, .72, day, 0, .8, day, dark ? .06 : .12, .805, hill, .19, 1, rock, dark ? .31 : .20), null, new Rect(0, 0, W, H));
            Glow(276, 649, 381, 63, day, dark ? .05 : .37);
            for (int i = 0; i < 460; i++)
            {
                double u = Rand(), x = W * Rand(), y = 646 + 154 * u * u;
                double length = 5 + (28 + 120 * u) * Rand();
                Oval(x, y, length, .22 + Rand() * .76, i % 3 == 0 ? rock : light, .018 + u * .043 * Rand());
            }
            // Shade the cloud edge behind small captions without dimming the lamps.
            if (dark) Glow(272, 579, 273, 139, 0x311B3D, .44);
            // Hold the warm edges, with a gentle return to indigo behind the index.
            if (dark) Glow(1152, 602, 233, 102, 0x261B39, .48);
            // Keep the bright points near the waterline and below the index
            // captions on shallow windows. Each reflection starts at its buoy.
            foreach (double x in new double[] { 42, 82, 109, 148, 166, 325, 477, 599, 730, 907, 1010, 1096, 1223, 1266, 1312, 1394 })
            {
                double y = 664 + Rand() * 6;
                Glow(x, y, 13, 7, day, .37);
                Oval(x, y, 1.6, 1.2, light, .72);
                for (int k = 0; k < 21; k++)
                {
                    double v = Rand();
                    Oval(x + v * (Rand() - .5) * 19, y + 5 + v * v * 51, 2 + Rand() * 6, .35 + Rand() * .47, day, (1 - v) * .17);
                }
            }

            pen.Pop();

            pen.PushTransform(new TranslateTransform(0, 24));
            Fill("M1446 659L1414 663L1409 676L1352 680L1326 693L1273 691L1244 701L1220 705L1209 719L1188 719L1158 743L1116 749L1080 777L1043 777L985 803H1446Z", rock, .73);
            Fill("M1446 698L1381 701L1364 712L1302 719L1271 748L1197 755L1150 782L1091 803H1446Z", rock, .93);
            Stroke("M1112 762L1162 752L1194 730M1277 705L1316 704L1343 692 M1232 716L1269 705 M1326 740L1367 721L1427 710", day, 1.7, .5);
            pen.Pop();
            pen.PushTransform(new TranslateTransform(-57, 52));
            Fill("M-14 635L51 660L68 676L128 687L136 702L184 711L215 733L280 749L335 787L402 808H-14Z", hill, .56);
            Fill("M-14 680L49 706L111 714L165 738L192 766L249 780L262 805H-14Z", rock, .66);
            for (int i = 0; i < 41; i++)
            {
                double x = Rand() * 171;
                At(x, 668 + x * .346, .32 + Rand() * .68);
                Fill("M-12 0L-5 -14H-10L-4 -24H-8L-2 -33H-5L0 -43L6 -32H3L9 -22H5L11 -12H6L13 0H2V8H-2V0Z", rock, .65);
                pen.Pop();
            }
            pen.Pop();
            for (int i = 0; i < 5; i++)
            {
                At(38 + 23 * i, 470 - 18 * Math.Sin(i * .95) - 7 * i, .54 + .28 * Rand(), -7 + i * 4);
                Fill("M-12 0Q-6 -2 0 3 Q6 -4 13 -2 Q6 0 0 7 Q-4 1 -12 0Z", rock, .60);
                pen.Pop();
            }
        }
    }
}
