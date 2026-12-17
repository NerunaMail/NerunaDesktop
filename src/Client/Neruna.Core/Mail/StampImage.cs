namespace Neruna.Core.Mail;

/// <summary>A picture as pixels: BGRA, not premultiplied, without padding between the lines.</summary>
public sealed record StampPicture(byte[] Pixels, int Width, int Height);

/// <summary>
/// Makes a stamp of a scanned or photographed signature: the paper becomes transparent, the ink stays, and what is empty
/// around it is cut off.
/// </summary>
public static class StampImage
{
    private const int Cells = 24;

    /// <summary>Whether the picture has transparent parts already (a logo as PNG): its background need not be removed.</summary>
    public static bool IsTransparent(StampPicture picture)
    {
        ArgumentNullException.ThrowIfNull(picture);
        var clear = 0;
        for (var i = 3; i < picture.Pixels.Length; i += 4)
        {
            clear += picture.Pixels[i] < 128 ? 1 : 0;
        }

        return clear > picture.Width * picture.Height / 50;
    }

    /// <param name="strength">0 – 1: how different from the paper something must be to stay (more removes shadows and specks, but also faint strokes).</param>
    public static StampPicture RemovePaper(StampPicture picture, double strength)
    {
        ArgumentNullException.ThrowIfNull(picture);
        var (width, height) = (picture.Width, picture.Height);
        var source = picture.Pixels;
        var result = new byte[source.Length];
        var paper = PaperOf(picture);

        // Below "from" it is paper, above "to" all ink; between them the soft edge of the stroke.
        var from = 0.06 + (Math.Clamp(strength, 0, 1) * 0.34);
        var to = from + 0.22;
        Span<double> background = stackalloc double[3];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var i = ((y * width) + x) * 4;
                double difference = 0;
                for (var c = 0; c < 3; c++)
                {
                    background[c] = paper.At(x, y, c);
                    difference = Math.Max(difference, (background[c] - source[i + c]) / Math.Max(background[c], 1));
                }

                var alpha = Math.Clamp((difference - from) / (to - from), 0, 1) * source[i + 3] / 255;
                if (alpha <= 0)
                {
                    continue;
                }

                // The ink's own colour, without the paper that shines through at the edge.
                var share = Math.Max(alpha, Math.Clamp(difference, 0.35, 1));
                for (var c = 0; c < 3; c++)
                {
                    result[i + c] = (byte)Math.Clamp((source[i + c] - ((1 - share) * background[c])) / share, 0, 255);
                }

                result[i + 3] = (byte)Math.Round(alpha * 255);
            }
        }

        return new StampPicture(result, width, height);
    }

    /// <summary>Without the empty border; single specks of dust do not keep it. A picture with nothing in it stays as it is.</summary>
    public static StampPicture Crop(StampPicture picture)
    {
        ArgumentNullException.ThrowIfNull(picture);
        var (width, height) = (picture.Width, picture.Height);
        var columns = new int[width];
        var rows = new int[height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                // Part of something: at least two neighbours are ink too.
                if (IsInk(x, y) && Neighbours(x, y) >= 2)
                {
                    columns[x]++;
                    rows[y]++;
                }
            }
        }

        bool IsInk(int x, int y) => x >= 0 && y >= 0 && x < width && y < height && picture.Pixels[(((y * width) + x) * 4) + 3] > 60;

        int Neighbours(int x, int y)
        {
            var count = 0;
            for (var dy = -1; dy <= 1; dy++)
            {
                for (var dx = -1; dx <= 1; dx++)
                {
                    count += (dx != 0 || dy != 0) && IsInk(x + dx, y + dy) ? 1 : 0;
                }
            }

            return count;
        }

        var left = Array.FindIndex(columns, c => c > 0);
        if (left < 0)
        {
            return picture;
        }

        var margin = Math.Max(2, width / 100);
        var right = Math.Min(width - 1, Array.FindLastIndex(columns, c => c > 0) + margin);
        var top = Math.Max(0, Array.FindIndex(rows, c => c > 0) - margin);
        var bottom = Math.Min(height - 1, Array.FindLastIndex(rows, c => c > 0) + margin);
        left = Math.Max(0, left - margin);

        var (newWidth, newHeight) = (right - left + 1, bottom - top + 1);
        var pixels = new byte[newWidth * newHeight * 4];
        for (var y = 0; y < newHeight; y++)
        {
            Array.Copy(picture.Pixels, (((top + y) * width) + left) * 4, pixels, y * newWidth * 4, newWidth * 4);
        }

        return new StampPicture(pixels, newWidth, newHeight);
    }

    /// <summary>A quarter turn clockwise.</summary>
    public static StampPicture Turn(StampPicture picture)
    {
        ArgumentNullException.ThrowIfNull(picture);
        var (width, height) = (picture.Height, picture.Width);
        var pixels = new byte[picture.Pixels.Length];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                Array.Copy(picture.Pixels, (((picture.Height - 1 - x) * picture.Width) + y) * 4, pixels, ((y * width) + x) * 4, 4);
            }
        }

        return new StampPicture(pixels, width, height);
    }

    // The colour of the paper, part by part: a photo is darker towards a corner or under a hand's shadow. In each cell
    // most is paper, so a bright value there is the paper's; between the cells it changes gradually.
    private static Paper PaperOf(StampPicture picture)
    {
        var across = Math.Clamp(picture.Width / 16, 1, Cells);
        var down = Math.Clamp(picture.Height / 16, 1, Cells);
        var values = new double[across, down, 3];
        var histogram = new int[256];
        for (var cy = 0; cy < down; cy++)
        {
            for (var cx = 0; cx < across; cx++)
            {
                var (x0, x1) = (cx * picture.Width / across, (cx + 1) * picture.Width / across);
                var (y0, y1) = (cy * picture.Height / down, (cy + 1) * picture.Height / down);
                for (var c = 0; c < 3; c++)
                {
                    Array.Clear(histogram);
                    for (var y = y0; y < y1; y++)
                    {
                        for (var x = x0; x < x1; x++)
                        {
                            histogram[picture.Pixels[(((y * picture.Width) + x) * 4) + c]]++;
                        }
                    }

                    var rest = (x1 - x0) * (y1 - y0) / 5;
                    var value = 255;
                    while (value > 0 && (rest -= histogram[value]) > 0)
                    {
                        value--;
                    }

                    values[cx, cy, c] = value;
                }
            }
        }

        // A cell full of ink is not dark paper: at least nearly as bright as the brightest around it.
        var even = new double[across, down, 3];
        for (var cy = 0; cy < down; cy++)
        {
            for (var cx = 0; cx < across; cx++)
            {
                for (var c = 0; c < 3; c++)
                {
                    var brightest = 0.0;
                    for (var ny = Math.Max(0, cy - 1); ny <= Math.Min(down - 1, cy + 1); ny++)
                    {
                        for (var nx = Math.Max(0, cx - 1); nx <= Math.Min(across - 1, cx + 1); nx++)
                        {
                            brightest = Math.Max(brightest, values[nx, ny, c]);
                        }
                    }

                    even[cx, cy, c] = Math.Max(values[cx, cy, c], brightest * 0.9);
                }
            }
        }

        return new Paper(even, (double)picture.Width / across, (double)picture.Height / down);
    }

    private sealed class Paper(double[,,] cells, double cellWidth, double cellHeight)
    {
        public double At(int x, int y, int channel)
        {
            var (across, down) = (cells.GetLength(0), cells.GetLength(1));
            var fx = Math.Clamp(((x + 0.5) / cellWidth) - 0.5, 0, across - 1);
            var fy = Math.Clamp(((y + 0.5) / cellHeight) - 0.5, 0, down - 1);
            var (x0, y0) = ((int)fx, (int)fy);
            var (x1, y1) = (Math.Min(x0 + 1, across - 1), Math.Min(y0 + 1, down - 1));
            var (dx, dy) = (fx - x0, fy - y0);
            return (((cells[x0, y0, channel] * (1 - dx)) + (cells[x1, y0, channel] * dx)) * (1 - dy))
                + (((cells[x0, y1, channel] * (1 - dx)) + (cells[x1, y1, channel] * dx)) * dy);
        }
    }
}
