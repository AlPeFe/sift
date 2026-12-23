using System.Buffers;
using SkiaSharp;

namespace Sift.Core.Vision;

public sealed class RentedImageTensor : IDisposable
{
    public const int ImageSize = 384;
    public const int PlaneLength = ImageSize * ImageSize;
    public const int TotalLength = 3 * PlaneLength;
    public static readonly long[] Shape = [1, 3, ImageSize, ImageSize];

    private float[]? _buffer;

    internal RentedImageTensor(float[] buffer)
    {
        _buffer = buffer;
    }

    public float[] Buffer => _buffer ?? throw new ObjectDisposedException(nameof(RentedImageTensor));
    public Memory<float> Memory => Buffer.AsMemory(0, TotalLength);

    public void Dispose()
    {
        var buf = Interlocked.Exchange(ref _buffer, null);
        if (buf is not null)
        {
            ArrayPool<float>.Shared.Return(buf, clearArray: false);
        }
    }
}

public static class ImageTensorPreprocessor
{
    public const long MaxImageFileBytes = 150L * 1024 * 1024; // 150 MB
    public const int MaxImageDimension = 20_000;              // 20k px per side
    public const long MaxDecodedPixels = 100_000_000L;        // 100 MP (~400 MB RGBA worst-case)

    // Precomputed byte -> (b / 255f - 0.5f) / 0.5f LUT: zero float division in hot loop.
    private static readonly float[] NormLut = BuildLut();
    private static readonly SKImageInfo TargetInfo = new(
        RentedImageTensor.ImageSize,
        RentedImageTensor.ImageSize,
        SKColorType.Rgba8888,
        SKAlphaType.Premul);
    private static readonly SKSamplingOptions BilinearSampling = new(SKFilterMode.Linear, SKMipmapMode.None);

    private static float[] BuildLut()
    {
        var lut = new float[256];
        for (int i = 0; i < 256; i++)
        {
            lut[i] = i * (2.0f / 255.0f) - 1.0f;
        }
        return lut;
    }

    public static RentedImageTensor PreprocessFile(string filePath)
    {
        var info = new FileInfo(filePath);
        if (!info.Exists || info.Length <= 0 || info.Length > MaxImageFileBytes)
            throw new InvalidDataException($"Image file missing or exceeds {MaxImageFileBytes / (1024 * 1024)} MB safety limit.");

        using var data = SKData.Create(filePath)
            ?? throw new InvalidDataException($"Unable to open image file: {filePath}");
        return DecodeAndEncode(data);
    }

    public static RentedImageTensor PreprocessStream(Stream stream)
    {
        if (stream.CanSeek && stream.Length > MaxImageFileBytes)
            throw new InvalidDataException($"Image stream exceeds {MaxImageFileBytes / (1024 * 1024)} MB safety limit.");

        using var data = SKData.Create(stream)
            ?? throw new InvalidDataException("Unable to read image stream.");
        return DecodeAndEncode(data);
    }

    private static unsafe RentedImageTensor DecodeAndEncode(SKData data)
    {
        using var codec = SKCodec.Create(data)
            ?? throw new InvalidDataException("Unsupported or corrupt image data.");

        // Anti pixel-flood / decompression bomb guard BEFORE allocating any SKBitmap
        var srcInfo = codec.Info;
        if (srcInfo.Width <= 0 || srcInfo.Height <= 0 ||
            srcInfo.Width > MaxImageDimension || srcInfo.Height > MaxImageDimension)
        {
            throw new InvalidDataException($"Image dimensions out of safe bounds: {srcInfo.Width}x{srcInfo.Height}");
        }

        // Ask native codec for scaled decode if source is much larger than 384x384 (massive speedup for 12MP+ photos!)
        var alphaType = srcInfo.AlphaType == SKAlphaType.Opaque ? SKAlphaType.Opaque : SKAlphaType.Premul;
        var decodeInfo = new SKImageInfo(srcInfo.Width, srcInfo.Height, SKColorType.Rgba8888, alphaType);
        if (srcInfo.Width > RentedImageTensor.ImageSize * 2 && srcInfo.Height > RentedImageTensor.ImageSize * 2)
        {
            float scale = Math.Max(
                (float)RentedImageTensor.ImageSize / srcInfo.Width,
                (float)RentedImageTensor.ImageSize / srcInfo.Height);
            var scaledSize = codec.GetScaledDimensions(Math.Min(1.0f, scale * 1.5f));
            decodeInfo = new SKImageInfo(scaledSize.Width, scaledSize.Height, SKColorType.Rgba8888, alphaType);
        }

        if (decodeInfo.Width <= 0 || decodeInfo.Height <= 0 ||
            (long)decodeInfo.Width * decodeInfo.Height > MaxDecodedPixels)
        {
            throw new InvalidDataException($"Decoded pixel count exceeds safe limit ({decodeInfo.Width}x{decodeInfo.Height}).");
        }

        using var decoded = new SKBitmap(decodeInfo);
        var result = codec.GetPixels(decodeInfo, decoded.GetPixels());
        if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
        {
            throw new InvalidDataException($"Failed to decode image: {result}");
        }

        SKBitmap? resizedOwner = null;
        SKBitmap finalBmp = decoded;
        try
        {
            if (decoded.Width != RentedImageTensor.ImageSize || decoded.Height != RentedImageTensor.ImageSize || alphaType != SKAlphaType.Opaque)
            {
                resizedOwner = new SKBitmap(TargetInfo);
                if (alphaType != SKAlphaType.Opaque)
                {
                    // Composite transparent PNGs/WebPs onto a clean white background (matches DeepGHS preprocessing)
                    using var canvas = new SKCanvas(resizedOwner);
                    canvas.Clear(SKColors.White);
                    using var srcImage = SKImage.FromBitmap(decoded);
                    canvas.DrawImage(srcImage, new SKRect(0, 0, RentedImageTensor.ImageSize, RentedImageTensor.ImageSize), BilinearSampling);
                }
                else if (!decoded.ScalePixels(resizedOwner, BilinearSampling))
                {
                    throw new InvalidOperationException("Failed to scale image to 384x384.");
                }
                finalBmp = resizedOwner;
            }

            var buffer = ArrayPool<float>.Shared.Rent(RentedImageTensor.TotalLength);
            try
            {
                const int plane = RentedImageTensor.PlaneLength;
                byte* src = (byte*)finalBmp.GetPixels().ToPointer();
                fixed (float* lut = NormLut)
                fixed (float* dstBase = buffer)
                {
                    float* rDst = dstBase;
                    float* gDst = dstBase + plane;
                    float* bDst = dstBase + (plane * 2);

                    // 4-pixel unrolled unsafe pointer loop: zero bounds checks on 147,456 pixels
                    int i = 0;
                    for (; i <= plane - 4; i += 4)
                    {
                        byte* p = src + (i << 2);
                        rDst[i] = lut[p[0]]; gDst[i] = lut[p[1]]; bDst[i] = lut[p[2]];
                        rDst[i + 1] = lut[p[4]]; gDst[i + 1] = lut[p[5]]; bDst[i + 1] = lut[p[6]];
                        rDst[i + 2] = lut[p[8]]; gDst[i + 2] = lut[p[9]]; bDst[i + 2] = lut[p[10]];
                        rDst[i + 3] = lut[p[12]]; gDst[i + 3] = lut[p[13]]; bDst[i + 3] = lut[p[14]];
                    }
                    for (; i < plane; i++)
                    {
                        byte* p = src + (i << 2);
                        rDst[i] = lut[p[0]]; gDst[i] = lut[p[1]]; bDst[i] = lut[p[2]];
                    }
                }

                return new RentedImageTensor(buffer);
            }
            catch
            {
                ArrayPool<float>.Shared.Return(buffer, clearArray: false);
                throw;
            }
        }
        finally
        {
            resizedOwner?.Dispose();
        }
    }
}
