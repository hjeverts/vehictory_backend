using NetVips;

namespace Vehictory.Api.Services;

// De upload is geen (leesbare) JPEG, PNG of WebP, of heeft te veel pixels.
public class InvalidImageException(string message, Exception? innerException = null)
    : Exception(message, innerException);

// Verkleint geüploade foto's en slaat ze op als JPEG, zonder metadata (dus ook zonder GPS-locatie).
public static class ImageProcessor
{
    // Een klein bestand kan uitpakken tot een enorme afbeelding; deze grens houdt het geheugengebruik beperkt.
    public const long MaxPixels = 120_000_000;

    private const int JpegQuality = 82;
    private const int ThumbnailJpegQuality = 75;
    private static readonly double[] White = [255, 255, 255];

    static ImageProcessor()
    {
        // libvips kan veel meer formaten lezen. Alleen toestaan wat we accepteren, zodat een lek in een
        // andere decoder niet via een upload te bereiken is.
        Operation.Block("VipsForeignLoad", true);
        Operation.Block("VipsForeignLoadJpeg", false);
        Operation.Block("VipsForeignLoadPng", false);
        Operation.Block("VipsForeignLoadWebp", false);
        // Elke upload is anders; de cache zou alleen foto's in het geheugen vasthouden.
        Cache.Max = 0;
    }

    // Herkent het formaat aan de eerste bytes; de bestandsnaam en het content-type zijn niet te vertrouwen.
    public static bool IsSupported(ReadOnlySpan<byte> raw) => raw switch
    {
        [0xFF, 0xD8, 0xFF, ..] => true,
        [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, ..] => true,
        [0x52, 0x49, 0x46, 0x46, _, _, _, _, 0x57, 0x45, 0x42, 0x50, ..] => true,
        _ => false,
    };

    // Draait de foto volgens de EXIF-oriëntatie en verkleint hem tot maxDimension (langste zijde, in pixels).
    // Kleinere foto's worden niet vergroot. Geef thumbnailDimension mee om ook een kleine variant te maken
    // (bv. voor lijstweergaves die geen volledige foto nodig hebben).
    public static (byte[] Content, string ContentType, byte[]? Thumbnail) Process(
        byte[] raw, int maxDimension, int? thumbnailDimension = null)
    {
        if (!IsSupported(raw)) throw new InvalidImageException("Geen JPEG, PNG of WebP.");

        try
        {
            // Leest alleen de header; de pixels worden pas bij het verkleinen uitgepakt.
            using (var header = Image.NewFromBuffer(raw))
            {
                if ((long)header.Width * header.Height > MaxPixels)
                    throw new InvalidImageException($"Meer dan {MaxPixels} pixels.");
            }

            var content = ToJpeg(raw, maxDimension, JpegQuality);
            var thumbnail = thumbnailDimension is int t ? ToJpeg(raw, t, ThumbnailJpegQuality) : null;
            return (content, "image/jpeg", thumbnail);
        }
        catch (VipsException exception)
        {
            throw new InvalidImageException("De afbeelding is niet te lezen.", exception);
        }
    }

    private static byte[] ToJpeg(byte[] raw, int maxDimension, int quality)
    {
        // Bewust niet Image.ThumbnailBuffer: die negeert failOn en slaat een half bestand gewoon op.
        using var source = Image.NewFromBuffer(raw, access: Enums.Access.Sequential, failOn: Enums.FailOn.Error);
        // Zet kleuren om naar sRGB: het kleurprofiel (bv. Display P3 van een iPhone) gaat met de metadata weg.
        using var resized = source.ThumbnailImage(maxDimension, height: maxDimension,
            size: Enums.Size.Down, outputProfile: "srgb");
        // JPEG kent geen transparantie.
        using var opaque = resized.HasAlpha() ? resized.Flatten(background: White) : resized.Copy();
        return opaque.JpegsaveBuffer(q: quality, optimizeCoding: true, keep: Enums.ForeignKeep.None);
    }
}
