// Bake water from the same scene masks used above the waterline.
// All coordinates are in the 1440 x 840 design canvas, before any window scaling.
using System;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace BayArt
{
    public static class WaterMirror
    {
        sealed class Mask
        {
            readonly byte[] pixels;
            readonly int width, height;
            readonly double left, top, sx, sy;
            readonly string directory, layer;

            public Mask(string folder, string name, int x, int y, int w, int h)
            {
                directory = folder;
                layer = name;
                using (var file = File.OpenRead(Path.Combine(folder, name + ".png")))
                {
                    var frame = BitmapFrame.Create(file, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                    var source = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
                    width = source.PixelWidth;
                    height = source.PixelHeight;
                    pixels = new byte[4 * width * height];
                    source.CopyPixels(pixels, 4 * width, 0);
                }
                left = x;
                top = y;
                sx = (double)width / w;
                sy = (double)height / h;
            }

            // One focus curve in panorama coordinates for both banks. An illumination
            // mask and the silhouette beside it must soften at the same rate.
            public void SoftenWest(double glow = 0)
            {
                var column = new double[height];
                var alpha = new byte[width * height];
                for (int x = 0; x < width; x++)
                {
                    // A separable kernel per column. Keep the bridge and the tall
                    // towers in focus, and spread each light farther to the west.
                    double position = left + (x + .5) / sx;
                    double sigma = 4.20 * Math.Pow(Unit(1 - position / 820), 1.32);
                    if (sigma < .25)
                    {
                        for (int y = 0; y < height; y++)
                        {
                            int i = y * width + x;
                            alpha[i] = pixels[4 * i + 3];
                        }
                        continue;
                    }
                    double[] wx = Kernel(sigma * sx), wy = sx == sy ? wx : Kernel(sigma * sy);
                    int start = Math.Max(-x, 1 - wx.Length), end = Math.Min(width - 1 - x, wx.Length - 1);
                    for (int y = 0; y < height; y++)
                    {
                        int i = y * width + x;
                        column[y] = 0;
                        for (int k = start; k <= end; k++)
                            column[y] += wx[Math.Abs(k)] * pixels[4 * (i + k) + 3];
                    }
                    // A few diffuse lights stay visible through the far bank's fog.
                    double gain = 1 + glow * Smooth((sigma - .25) / 3.5);
                    for (int y = 0; y < height; y++)
                    {
                        double value = 0;
                        int first = Math.Max(-y, 1 - wy.Length), last = Math.Min(height - 1 - y, wy.Length - 1);
                        for (int k = first; k <= last; k++)
                            value += wy[Math.Abs(k)] * column[y + k];
                        alpha[y * width + x] = (byte)Math.Min(255, Math.Round(value * gain));
                    }
                }
                for (int i = 0; i < alpha.Length; i++) pixels[4 * i + 3] = alpha[i];
                Save(directory, layer, width, height, alpha);
            }

            static double[] Kernel(double sigma)
            {
                var weights = new double[1 + (int)Math.Ceiling(3.5 * sigma)];
                weights[0] = 1;
                double mass = 1;
                for (int k = 1; k < weights.Length; k++)
                {
                    weights[k] = Math.Exp(-.5 * k * k / (sigma * sigma));
                    mass += 2 * weights[k];
                }
                for (int k = 0; k < weights.Length; k++) weights[k] /= mass;
                return weights;
            }

            public double Alpha(double x, double y)
            {
                double u = (x - left) * sx - .5, v = (y - top) * sy - .5;
                if (u < 0 || v < 0 || u >= width - 1 || v >= height - 1) return 0;
                int i = (int)u, j = (int)v;
                int p = 4 * (i + j * width) + 3, q = p + 4 * width;
                double a = pixels[p] + (pixels[p + 4] - pixels[p]) * (u - i);
                double b = pixels[q] + (pixels[q + 4] - pixels[q]) * (u - i);
                return (a + (b - a) * (v - j)) / 255;
            }
        }

        static double Unit(double x) { return Math.Min(1, Math.Max(0, x)); }
        static double Smooth(double x) { x = Unit(x); return x * x * (3 - 2 * x); }

        // Nearby facets of the same wave move both the lights and their buildings.
        // Keep ripples very short at contact, increasing with distance from the quay.
        static void Wave(double x, double y, double d, out double dx, out double dy, out double glint)
        {
            double f = Unit(d / 165);
            double a = Math.Sin(.033 * x + .49 * y + 2.3 * Math.Sin(.016 * x - .67 * y));
            double b = Math.Sin(.091 * x - 1.33 * y + 1.8 * Math.Sin(.024 * x + .17 * y));
            double c = Math.Sin(.061 * x + 2.41 * y + 2.7 * a + 1.9 * b);
            double wave = .54 * a + .28 * b + .18 * c;
            double contact = Smooth(d / 9);
            dx = contact * (3 + f * 13) * (.35 * a + .43 * b + .22 * c);
            dy = contact * (3.4 + f * 14) * wave;
            glint = Smooth(.43 + .45 * b + .39 * c - .32 * a);
        }

        static void Save(string folder, string name, int w, int h, byte[] alpha)
        {
            var pixels = new byte[4 * w * h];
            for (int i = 0; i < alpha.Length; ++i)
            {
                if (alpha[i] == 0) continue;
                int k = 4 * i;
                pixels[k] = pixels[k + 1] = pixels[k + 2] = 255;
                pixels[k + 3] = alpha[i];
            }
            var image = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, 4 * w);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using (var file = File.Create(Path.Combine(folder, name + ".png"))) encoder.Save(file);
        }

        static byte Byte(double light) { return (byte)Math.Round(255 * Unit(light)); }

        static void Skyline(string folder)
        {
            var towers = new Mask(folder, "Towers", 380, 160, 1160, 400);
            var windows = new Mask(folder, "Windows", 380, 160, 1160, 400);
            var neon = new Mask(folder, "NeonTrim", 380, 160, 1160, 400);
            var shore = new Mask(folder, "CityLights", 420, 294, 1130, 260);
            var far = new Mask(folder, "Harbor", -80, 180, 1600, 380);
            var west = new Mask(folder, "DuskInlet", -32, 304, 752, 240);
            var quay = new Mask(folder, "QuayLights", -32, 304, 704, 336);
            // Bake the night lights before projecting them onto the ripples.
            windows.SoftenWest();
            neon.SoftenWest();
            quay.SoftenWest(.57);
            const int w = 1464, h = 310;
            var shade = new byte[w * h];
            var light = new byte[w * h];
            for (int j = 0; j < h; j++)
                for (int i = 0; i < w; i++)
                {
                    double x = i + .5 - 12, y = j + .5 + 490;
                    // The promenade at the left bank meets the more distant shore near x = 500.
                    double blend = Smooth((x - 412) / 142);
                    double line = 495 + 9 * Unit(x / 480) + 15 * blend;
                    double d = y - line;
                    if (d <= 0) continue;
                    double dx, dy, glint;
                    Wave(x, y, d, out dx, out dy, out glint);
                    double u = x + dx, v = line - d / .77 + dy;
                    double silhouette = Math.Max(.53 * far.Alpha(u, v),
                        (1 - blend) * west.Alpha(u, v) + blend * towers.Alpha(u, v));
                    // The promenade lamps continue in front of the towers, past the skyline blend.
                    double lights = quay.Alpha(u, v) +
                        blend * (windows.Alpha(u, v) + .69 * neon.Alpha(u, v) + .83 * shore.Alpha(u, v));
                    double fade = Smooth(d / 8) * (1 - Smooth((d - 38) / 211));
                    int k = j * w + i;
                    shade[k] = Byte(silhouette * fade * (.64 - .35 * glint));
                    // The foreground palms and sheltered inlet receive less direct light.
                    double exposure = (.74 + .26 * blend) * (1 - .43 * Smooth((x - 1130) / 169));
                    light[k] = Byte(lights * exposure * fade * (.33 + 2.45 * glint));
                }
            Save(folder, "Tide", w, h, shade);
            Save(folder, "NightTide", w, h, light);
            // Only soften the visible night bank after sampling its geometry:
            // the silhouette reflection is also used by the morning scene.
            west.SoftenWest();
            // Match the morning facade to the sunlit windows on the same bank.
            new Mask(folder, "Inlet", -32, 320, 784, 464).SoftenWest();
            new Mask(folder, "FirstLight", -32, 300, 1552, 540).SoftenWest();
        }

        // Keep the deck and lamp reflections in their own original masks. This way
        // the bridge, piers and their full reflections share one parallax transform.
        static void Bridge(string folder)
        {
            const int left = 380, top = 265, w = 1130, h = 475;
            var bridge = new Mask(folder, "Promenade", left, top, w, 320);
            var lamps = new Mask(folder, "Avenue", 405, 290, 1120, 286);
            var shade = new byte[w * h];
            var light = new byte[w * h];
            for (int i = 0; i < w; i++)
            {
                double x = i + .5 + left;
                // The two main suspension towers enter the bay a little below the smaller piers.
                double line = 538 + 6 * Smooth(bridge.Alpha(x, 541) * 1.65);
                for (int j = 0; j < h; j++)
                {
                    double y = j + .5 + top;
                    double d = y - line;
                    int p = j * w + i;
                    if (d <= 0)
                    {
                        shade[p] = Byte(bridge.Alpha(x, y));
                        light[p] = Byte(lamps.Alpha(x, y));
                        continue;
                    }
                    double dx, dy, glint;
                    Wave(x, y, d, out dx, out dy, out glint);
                    double u = x + dx, v = line - d / .80 + dy;
                    double fade = 1 - Smooth((d - 8) / 171);
                    double strength = (.44 - .31 * glint) * fade + .23 * (1 - Smooth(d / 4));
                    shade[p] = Byte(bridge.Alpha(u, v) * strength);
                    light[p] = Byte(lamps.Alpha(u, v) * fade * (.21 + 1.12 * glint));
                }
            }
            Save(folder, "Promenade", w, h, shade);
            Save(folder, "Avenue", w, h, light);
        }

        public static void Render(string folder)
        {
            Skyline(folder);
            Bridge(folder);
        }
    }
}
