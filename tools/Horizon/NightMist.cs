// Offline weather plates for the three existing depth planes. All dimensions
// are in the artwork's 1440 x 840 space. No noise runs in the launcher.
using System;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace BayArt
{
    public static class NightMist
    {
        static double Clamp(double x) { return x < 0 ? 0 : x > 1 ? 1 : x; }
        static double Smooth(double x) { x = Clamp(x); return x * x * (3 - 2 * x); }
        static double Bell(double x) { return Math.Exp(-x * x); }
        static double Mix(double a, double b, double f) { return a + f * (b - a); }

        // Smooth value noise. Each field has its own wind direction and scale.
        static double Lattice(int x, int y)
        {
            unchecked
            {
                uint v = (uint)(x * 1511 + y * 45491 + 1987);
                v ^= v >> 15;
                v *= 2246822519u;
                v ^= v >> 13;
                v *= 3266489917u;
                v ^= v >> 16;
                return v / 2147483648.0 - 1;
            }
        }

        static double Noise(double x, double y)
        {
            int i = (int)Math.Floor(x), j = (int)Math.Floor(y);
            double u = Smooth(x - i), v = Smooth(y - j);
            return Mix(Mix(Lattice(i, j), Lattice(i + 1, j), u),
                       Mix(Lattice(i, j + 1), Lattice(i + 1, j + 1), u), v);
        }

        static double Vapour(double x, double y)
        {
            double sum = 0, a = .57;
            for (int i = 0; i < 5; ++i)
            {
                sum += a * Noise(x, y);
                double next = 1.82 * x + .88 * y;
                y = 1.82 * y - .88 * x;
                x = next;
                a *= .49;
            }
            return sum;
        }

        enum Plane { Offshore, Inlet, Piers }

        static void Paint(string path, Plane plane, int top, int height)
        {
            // Bilinear reconstruction is sufficient at this cloud scale.
            const int w = 864;
            int h = height * w / 1440;
            // Keep distant banks soft while letting a little more of the quay and pier lights through.
            double density = plane == Plane.Offshore ? .92 : plane == Plane.Inlet ? .87 : .85;
            byte[] pixels = new byte[w * h * 4];
            for (int j = 0; j < h; ++j)
                for (int i = 0; i < w; ++i)
                {
                    double x = (i + .5) * 1440 / w, y = top + (j + .5) * height / h;
                    double u = x / 159 + (int)plane * 21;
                    double v = y / 53;
                    double shear = Noise(.83 * u, .73 * v) * .82 + Noise(2.31 * u, 1.55 * v) * .25;
                    double eddy = Vapour(u - .26 * shear, v + shear);
                    double wisps = Vapour(u * 1.89 + 38, (v + .63 * eddy + shear * .2) * 3.7);
                    double sun = Bell((x - 1032) / 264);
                    double opticalDepth, warm, light;
                    double lanterns = 0;
                    if (plane == Plane.Offshore)
                    {
                        // Unequal banks run through the sun and around the far skyline.
                        double ridge = y - 371 + 73 * eddy + 14 * wisps + 32 * Math.Sin(.007 * x);
                        double stratus = Bell((y - 307 - .06 * (x - 900) + 48 * shear + 13 * eddy) / 26);
                        opticalDepth = (.50 + .41 * eddy + .16 * wisps) * Bell(ridge / 130)
                                     + .35 * stratus + .44 * Bell((y - 448) / 67);
                        opticalDepth *= 1 - .59 * sun;
                        warm = sun * (.95 + .09 * eddy);
                        light = -12 + 19 * eddy + 4 * wisps;
                        // A little reflected sunset behind the west bank separates its roofs
                        // from the sky without lifting the navigation or the wordmark.
                        double afterglow = Bell((x - 275) / 314)
                                         * Bell((y - 397 + 16 * shear + 13 * eddy) / 71)
                                         * (1 - Smooth((x - 500) / 285));
                        warm += .74 * afterglow;
                        light += 54 * afterglow;
                        opticalDepth += .83 * afterglow;
                    }
                    else if (plane == Plane.Inlet)
                    {
                        // Condensation hugs the waterfront. A break in the cloud
                        // exposes the spire while the base of each block recedes.
                        double line = 456 + 22 * Math.Sin(.009 * x) + 38 * shear;
                        double bank = Bell((y - line + 53 * eddy + 15 * wisps) / 76);
                        double ribbon = Bell((y - line + 52 + 32 * eddy + 11 * wisps) / 24);
                        double west = Bell((x - 235) / 377);
                        double gap = Bell((x - 281) / 133) * Bell((y - 376) / 109);
                        double upper = Bell((y - 342 + 30 * shear) / 134);
                        opticalDepth = (.19 + .09 * west + .29 * eddy) * upper
                                     + (.81 + .65 * eddy + .28 * wisps + .07 * west) * bank
                                     + (.29 + .38 * wisps) * ribbon;
                        opticalDepth *= 1 - .59 * sun - .48 * gap;
                        // Light collected by low cloud above the west bank and around the tower crowns.
                        lanterns = .58 * Bell((x - 281) / 32) * Bell((y - 363) / 33)
                                 + .64 * Bell((x - 771) / 56) * Bell((y - 289) / 46)
                                 + .43 * Bell((x - 842) / 21) * Bell((y - 329) / 30);
                        double promenade = .48 + .43 * Noise(x / 31, 7) + .33 * Noise(x / 13, 2);
                        lanterns += Math.Max(0, promenade) * Bell((y - 470 - .031 * x + 9 * shear) / 17)
                                    * (1 - Smooth((x - 440) / 255));
                        // A few groups of lit windows shine through the thinner air.
                        double quayside = Bell((y - 421 - 17 * shear) / 26) * Bell((x - 267) / 211);
                        lanterns += Math.Max(0, Noise(x / 34, y / 24)) * quayside * .66;
                        warm = sun * 1.03 + .19 * Bell((x - 801) / 152);
                        // A cooler wind-driven bank weaves between districts.
                        double front = y - 403 + 8 * Math.Sin(.019 * x) + 39 * eddy + 14 * wisps + 19 * shear;
                        double drift = Bell(front / 23) * Bell((x - 571) / 350);
                        opticalDepth += .43 * drift;
                        light = 1 + 20 * eddy + 9 * wisps + 15 * drift;
                    }
                    else
                    {
                        // Only the distant end and feet of the span enter sea smoke.
                        double low = Bell((y - 533 + 22 * shear + 19 * eddy + 12 * wisps) / 40);
                        double high = Bell((y - 493 + 44 * shear + 12 * wisps) / 54);
                        double falloff = 1 - .8 * Smooth((x - 674) / 650);
                        opticalDepth = (.58 + .42 * eddy + .32 * wisps) * low * falloff
                                     + .38 * high * Bell((x - 628) / 214);
                        warm = .86 * sun;
                        double seaSmoke = Bell((y - 525 + 7 * wisps + 12 * eddy - 9 * shear) / 14)
                                        * Bell((x - 797) / 390);
                        opticalDepth += .39 * seaSmoke;
                        light = 6 + 17 * eddy + 12 * wisps + 12 * seaSmoke;
                        opticalDepth += .24 * Bell((y - 546 - 13 * eddy + 7 * wisps) / 14)
                                      * Bell((x - 946) / 359);
                    }
                    double margin = Smooth(Math.Min(y - top, top + height - y) / 48);
                    // The low sun burns through the upper cloud more than the sea smoke below it.
                    double sunlight = Bell((x - 1032) / 174) * Bell((y - 348) / 134);
                    // Settle the fog closer to the water, leaving the upper violet sky clear.
                    double settled = .58 + .42 * Smooth((y - 255) / 157);
                    double opacity = (1 - Math.Exp(-Math.Max(0, opticalDepth))) * margin
                                   * density * settled * (1 - .94 * sunlight);
                    // Let the upper storeys emerge first. Keep sea smoke at
                    // the foot of each building and on the far end of the bridge.
                    if (plane == Plane.Inlet)
                    {
                        // Follow the rising roofline in one sweep. Separate clearings
                        // leave a dark column of fog where the two shores meet.
                        double rise = Smooth((x - 402) / 359);
                        double fromRoof = y - Mix(407 + 14 * shear, 361, rise);
                        double roofs = Bell(fromRoof / Mix(86, 140, rise));
                        double east = Bell(Math.Max(0, x - 761) / 128) * (1 - Smooth((x - 852) / 64));
                        // The western bank recedes into cooler air. Keep the change
                        // gradual all the way across the gap between the skylines.
                        double west = 1 - Smooth(x / 780);
                        opacity *= 1 - Mix(.58, .45, rise) * roofs * east * (1 - .59 * west);
                        light += 9 * west * roofs;
                        // Scattered window light follows the quay into the inlet.
                        double reflection = roofs * (1 - rise) * Bell((y - 454 + 10 * eddy) / 57);
                        light += 30 * reflection;
                        warm += .32 * reflection;
                    }
                    // At dusk the shaded bank scatters violet sky light rather than daylight blue.
                    double tint = Clamp(warm + .89 * lanterns);
                    light += 33 * lanterns + 18 * sunlight;
                    int k = 4 * (j * w + i);
                    pixels[k] = (byte)Math.Min(255, Mix(125, 111, tint) + light);
                    pixels[k + 1] = (byte)Math.Min(255, Mix(72, 156, tint) + light + 17 * sunlight);
                    pixels[k + 2] = (byte)Math.Min(255, Mix(91, 254, tint) + light);
                    pixels[k + 3] = (byte)Math.Round(opacity * 255);
                }
            var image = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, w * 4);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using (var stream = File.Create(path)) encoder.Save(stream);
        }

        public static void Render(string folder)
        {
            Paint(Path.Combine(folder, "Offshore.png"), Plane.Offshore, 80, 475);
            Paint(Path.Combine(folder, "InletFog.png"), Plane.Inlet, 155, 495);
            Paint(Path.Combine(folder, "PierMist.png"), Plane.Piers, 355, 305);
        }
    }
}
