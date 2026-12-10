using System.Text;
using Microsoft.AspNetCore.Http;
using NetVips;
using Vehictory.Api.Controllers;
using Vehictory.Api.Services;

namespace Vehictory.Api.Tests;

public class ImageProcessorTests
{
    private static readonly double[] Red = [200, 30, 30];
    private static readonly double[] Blue = [30, 30, 200];
    private static readonly double[] White = [255, 255, 255];

    private static Image Solid(int width, int height, double[] color) =>
        Image.Black(width, height, bands: 3).Linear([1, 1, 1], color).Cast(Enums.BandFormat.Uchar)
            .Copy(interpretation: Enums.Interpretation.Srgb);

    private static void AssertColor(double[] expected, Image image, int x, int y)
    {
        var actual = image.Getpoint(x, y);
        Assert.Equal(3, actual.Length);
        for (var i = 0; i < 3; i++) Assert.InRange(actual[i], expected[i] - 8, expected[i] + 8);
    }

    private static void AssertJpeg(byte[] content) => Assert.Equal([0xFF, 0xD8, 0xFF], content[..3]);

    [Theory]
    [InlineData("jpeg")]
    [InlineData("png")]
    [InlineData("webp")]
    public void Resizes_every_accepted_format_to_jpeg(string format)
    {
        using var source = Solid(2000, 1000, Red);
        var raw = format switch
        {
            "jpeg" => source.JpegsaveBuffer(),
            "png" => source.PngsaveBuffer(),
            _ => source.WebpsaveBuffer(),
        };

        var (content, contentType, thumbnail) = ImageProcessor.Process(raw, 1600, 320);

        Assert.Equal("image/jpeg", contentType);
        AssertJpeg(content);
        AssertJpeg(thumbnail!);
        using var large = Image.NewFromBuffer(content);
        using var small = Image.NewFromBuffer(thumbnail!);
        Assert.Equal((1600, 800), (large.Width, large.Height));
        Assert.Equal((320, 160), (small.Width, small.Height));
        AssertColor(Red, large, 800, 400);
        AssertColor(Red, small, 160, 80);
    }

    [Fact]
    public void Small_image_is_not_enlarged_and_thumbnail_is_optional()
    {
        using var source = Solid(100, 50, Red);

        var (content, _, thumbnail) = ImageProcessor.Process(source.PngsaveBuffer(), 512);

        using var result = Image.NewFromBuffer(content);
        Assert.Equal((100, 50), (result.Width, result.Height));
        Assert.Null(thumbnail);
    }

    [Fact]
    public void Rotated_photo_is_turned_upright()
    {
        // Links rood, rechts blauw. Oriëntatie 6: 90° met de klok mee draaien, dus rood hoort boven.
        using var source = Solid(400, 400, Red).Join(Solid(400, 400, Blue), Enums.Direction.Horizontal)
            .Mutate(m => m.Set(GValue.GIntType, "orientation", 6));

        var (content, _, thumbnail) = ImageProcessor.Process(source.JpegsaveBuffer(), 400, 100);

        using var result = Image.NewFromBuffer(content);
        Assert.Equal((200, 400), (result.Width, result.Height));
        AssertColor(Red, result, 100, 50);
        AssertColor(Blue, result, 100, 350);
        // Geen oriëntatie meer in het resultaat, anders draait de browser de foto nog een keer.
        Assert.False(result.Contains("orientation") && (int)result.Get("orientation") != 1);
        using var small = Image.NewFromBuffer(thumbnail!);
        Assert.Equal((50, 100), (small.Width, small.Height));
    }

    [Fact]
    public void Location_and_other_metadata_are_removed()
    {
        using var source = Solid(800, 600, Red).Mutate(m =>
        {
            m.Set(GValue.GStrType, "exif-ifd0-Make", "Testcamera");
            m.Set(GValue.GStrType, "exif-ifd3-GPSLatitude", "52/1 5/1 30/1");
            m.Set(GValue.GStrType, "exif-ifd3-GPSLongitude", "5/1 7/1 10/1");
        });
        var raw = source.JpegsaveBuffer();
        using (var check = Image.NewFromBuffer(raw))
            Assert.Contains(check.GetFields(), f => f.Contains("GPSLatitude")); // anders test dit niets

        var (content, _, thumbnail) = ImageProcessor.Process(raw, 400, 100);

        foreach (var output in new[] { content, thumbnail! })
        {
            using var result = Image.NewFromBuffer(output);
            Assert.DoesNotContain(result.GetFields(), f => f.StartsWith("exif-") || f is "xmp-data" or "iptc-data" or "icc-profile-data");
            Assert.DoesNotContain("Testcamera", Encoding.Latin1.GetString(output));
        }
    }

    [Fact]
    public void Transparent_png_gets_a_white_background()
    {
        using var alpha = Image.Black(200, 100).Insert(Image.Black(100, 100).Linear([1], [255]), 0, 0).Cast(Enums.BandFormat.Uchar);
        using var source = Solid(200, 100, Red).Bandjoin(alpha).Copy(interpretation: Enums.Interpretation.Srgb);

        var (content, _, _) = ImageProcessor.Process(source.PngsaveBuffer(), 512);

        using var result = Image.NewFromBuffer(content);
        AssertColor(Red, result, 40, 50);
        AssertColor(White, result, 160, 50);
    }

    [Fact]
    public void Wide_gamut_photo_keeps_its_colors()
    {
        // Zoals een iPhone: pixels in Display P3 met het profiel erbij.
        using var source = Solid(200, 200, Red).IccTransform("p3", inputProfile: "srgb");
        Assert.True(Math.Abs(source.Getpoint(0, 0)[0] - Red[0]) > 8); // de ruwe waarden zijn echt anders

        var (content, _, _) = ImageProcessor.Process(source.JpegsaveBuffer(q: 95), 100);

        using var result = Image.NewFromBuffer(content);
        AssertColor(Red, result, 50, 50);
    }

    [Fact]
    public void Grayscale_photo_works()
    {
        using var source = Image.Black(300, 200).Linear([1], [128]).Cast(Enums.BandFormat.Uchar);

        var (content, _, _) = ImageProcessor.Process(source.JpegsaveBuffer(), 150);

        using var result = Image.NewFromBuffer(content);
        Assert.Equal((150, 100), (result.Width, result.Height));
        Assert.InRange(result.Getpoint(75, 50)[0], 120, 136);
    }

    [Fact]
    public void Image_with_too_many_pixels_is_refused()
    {
        // Egaal zwart: een klein bestand, maar 132 miljoen pixels.
        var png = Image.Black(12_000, 11_000).PngsaveBuffer();
        Assert.True(png.Length < 2 * 1024 * 1024);

        var exception = Assert.Throws<InvalidImageException>(() => ImageProcessor.Process(png, 512));

        Assert.Contains("pixels", exception.Message);
    }

    public static TheoryData<string, byte[]> BadFiles()
    {
        using var noise = Image.Gaussnoise(600, 600, mean: 128, sigma: 40).Cast(Enums.BandFormat.Uchar);
        var jpeg = noise.JpegsaveBuffer();
        var png = noise.PngsaveBuffer();
        return new()
        {
            { "tekst", "geen afbeelding"u8.ToArray() },
            { "svg", "<svg xmlns='http://www.w3.org/2000/svg' width='9' height='9'/>"u8.ToArray() },
            { "gif", "GIF89a\x01\x00\x01\x00\x00\x00\x00;"u8.ToArray() },
            { "tiff", [0x49, 0x49, 0x2A, 0x00, 0x08, 0x00, 0x00, 0x00] },
            { "alleen een JPEG-kop", [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10] },
            { "alleen een WebP-kop", "RIFF\x04\x00\x00\x00WEBP"u8.ToArray() },
            { "halve JPEG", jpeg[..(jpeg.Length / 2)] },
            { "halve PNG", png[..(png.Length / 2)] },
        };
    }

    private static FormFile Upload(byte[] content) => new(new MemoryStream(content), 0, content.Length, "file", "foto.jpg");

    // De gebruiker hoort een nette melding te krijgen, geen serverfout.
    [Theory]
    [MemberData(nameof(BadFiles))]
    public async Task Bad_upload_gives_a_message(string name, byte[] content)
    {
        Assert.NotEmpty(name);

        var photo = await AuthController.ReadImage(Upload(content), 1600, 320);
        Assert.Equal("Gebruik een JPEG-, PNG- of WebP-afbeelding.", photo.Error);
        Assert.Null(photo.Content);

        var attachment = await MaintenanceEntriesController.ReadAttachment(Upload(content));
        Assert.Equal("Gebruik een JPEG-, PNG-, WebP-afbeelding of een PDF.", attachment.Error);
        Assert.Null(attachment.Attachment);
    }

    [Fact]
    public async Task Pdf_attachment_is_stored_unchanged()
    {
        var pdf = "%PDF-1.7 test"u8.ToArray();

        var (attachment, error) = await MaintenanceEntriesController.ReadAttachment(Upload(pdf));

        Assert.Null(error);
        Assert.Equal("application/pdf", attachment!.ContentType);
        Assert.Equal(pdf, attachment.Content);
        Assert.Null(attachment.Thumbnail);
    }
}
