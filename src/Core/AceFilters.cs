using System;
using static MoaZip.Core.AceArchive;

namespace MoaZip.Core;

internal sealed partial class AceDecoder
{
    // Each sample lane chooses between the last sample and a four-tap
    // predictor. Each group of 32 bytes adapts one coefficient.
    private sealed class Channel
    {
        private readonly int[] changes = new int[4], weights = new int[4], cost = new int[9];
        private int sample, count, magnitude, run = -1;
        private int linearError, holdError, oldLinear, oldHold;

        private static int Width(int v)
        {
            int n = 0;
            for (int i = Math.Abs((int)(sbyte)v); i > 0; i >>= 1) ++n;
            return n;
        }

        internal int Next(int lane, Func<int, int> read)
        {
            int value = 0;
            if (run <= 0)
            {
                int code = read(3 * lane + (run == 0 ? 2 : magnitude > 40 ? 1 : 0));
                if (code == 288) return -1;
                if (code > 288) throw Invalid();
                if (run == 0) { value = code; run = -1; }
                else if (code < 32) run = code;
                else
                {
                    value = code - 32;
                    magnitude = (magnitude * 7 >> 3) + value;
                }
            }
            else --run;

            int prediction = sample * 8;
            for (int i = 0; i < 4; ++i) prediction += changes[i] * weights[i];
            prediction >>= 3;
            int signed = (value >> 1) ^ -(value & 1);
            int current = (sbyte)(signed + (linearError > holdError ? sample : prediction));
            int error = (sbyte)(prediction - current) * 8;
            for (int i = 0; i < 4; ++i)
            {
                cost[i * 2] += Math.Abs(error - changes[i]);
                cost[i * 2 + 1] += Math.Abs(error + changes[i]);
            }
            cost[8] += Math.Abs(error);
            int delta = (sbyte)(current - sample);
            linearError += Width(error >> 3);
            holdError += Width(delta);
            sample = current;
            if ((++count & 31) == 0)
            {
                int best = 0;
                for (int i = 1; i < cost.Length; ++i)
                    if (cost[i] < cost[best]) best = i;
                Array.Clear(cost, 0, cost.Length);
                if (best < 8)
                {
                    int index = best / 2;
                    weights[index] = Math.Max(-17, Math.Min(17, weights[index] + ((best & 1) == 0 ? -1 : 1)));
                }
                if ((count & 255) == 0)
                {
                    oldLinear = linearError -= oldLinear;
                    oldHold = holdError -= oldHold;
                }
            }
            changes[3] = changes[2];
            changes[2] = changes[1];
            changes[1] = delta - changes[0];
            changes[0] = delta;
            return (byte)current;
        }
    }

    private static readonly int[,] Lanes = { { 0, 0, 0, 0 }, { 0, 1, 0, 1 }, { 0, 1, 0, 2 }, { 1, 0, 2, 0 } };

    private void Sound(Bits bits, int type)
    {
        var channels = new Channel[Math.Min(3, type + 1)];
        for (int i = 0; i < channels.Length; ++i) channels[i] = new Channel();
        var models = new Codes[3 * channels.Length];
        int left = 0;
        int Symbol(int model)
        {
            if (left == 0)
            {
                token.ThrowIfCancellationRequested();
                for (int i = 0; i < models.Length; ++i) models[i] = Codes.Read(bits, 10, 289);
                left = bits.Take(15);
                if (left == 0) throw Invalid();
            }
            --left;
            return models[model].Next(bits);
        }
        Func<int, int> next = Symbol;
        for (long i = 0; produced < length; ++i)
        {
            int index = Lanes[type, (int)(i & 3)];
            int sample = channels[index].Next(index, next);
            if (sample == -1) break;
            Remember((byte)sample);
            Write((byte)sample);
        }
    }

    private static int Rice(Bits bits, int shift, int limit)
    {
        int value = bits.Take(shift);
        while (bits.Take(1) != 0)
        {
            value += 1 << shift;
            if (value > limit) throw Invalid();
        }
        return value <= limit ? value : throw Invalid();
    }

    private sealed class PixelModel
    {
        private int samples, average = 4, choice;
        private readonly int[] errors = new int[4];
        private static int Width(int n)
        {
            int width = 0;
            while (n != 0) { ++width; n >>= 1; }
            return width;
        }

        internal byte Decode(Bits bits, int a, int b, int c)
        {
            int Predict(int kind) => kind switch
            {
                0 => a, 1 => b, 2 => (a + b) / 2, _ => (byte)(a + b - c)
            };
            int residual = Rice(bits, Width(average / ++samples), 255);
            int diff = (residual >> 1) ^ -(residual & 1);
            byte x = (byte)(Predict(choice) + diff);
            average += Math.Abs(diff);
            if (samples == 128) { samples /= 2; average /= 2; }
            bool rescale = false;
            choice = 0;
            for (int i = 0; i < 4; ++i)
            {
                int d = (sbyte)(x - Predict(i));
                errors[i] += Width(d < 0 ? -2 * d - 1 : 2 * d);
                if (errors[i] > 127) rescale = true;
                if (errors[i] < errors[choice]) choice = i;
            }
            if (rescale) for (int i = 0; i < 4; ++i) errors[i] >>= 1;
            return x;
        }
    }

    // The image model uses three neighbouring differences, quantized to
    // -4..4. Planes after the first may be stored relative to the previous one.
    private void Picture(Bits bits)
    {
        static int Quantize(int v) => Math.Sign(v) * (Math.Abs(v) switch
        {
            0 => 0, <= 2 => 1, <= 6 => 2, <= 20 => 3, _ => 4
        });
        int width = Rice(bits, 12, 1 << 24), planes = Rice(bits, 2, 64);
        if (planes == 0 || width < planes) throw Invalid();
        var models = new PixelModel[730];
        var row = new byte[width + planes];
        var previous = new byte[width + planes];
        while (produced < length && bits.Take(1) != 0)
        {
            for (int p = 0; p < planes; ++p)
            {
                int kind = p == 0 ? 0 : bits.Take(2);
                if (kind == 3) throw Invalid();
                int Offset(byte[] line, int column) => kind switch
                {
                    0 => 0, 1 => line[column - 1] - 128, _ => (line[column - 1] * 11 >> 4) - 128
                };
                int left = kind == 0 ? 0 : 128, above = left;
                int next = (byte)(previous[p] - Offset(previous, p));
                for (int col = p; col < width; col += planes)
                {
                    int corner = above;
                    above = next;
                    next = (byte)(previous[col + planes] - Offset(previous, col + planes));
                    int context = Math.Abs(81 * Quantize(next - above) + 9 * Quantize(above - corner) + Quantize(corner - left));
                    var model = models[context + (p == 0 ? 0 : 365)] ??= new PixelModel();
                    left = model.Decode(bits, above, left, corner);
                    row[col] = (byte)(left + Offset(row, col));
                }
            }
            for (int col = 0; col < width && produced < length; ++col)
            {
                Remember(row[col]);
                Write(row[col]);
            }
            (row, previous) = (previous, row);
        }
    }
}
