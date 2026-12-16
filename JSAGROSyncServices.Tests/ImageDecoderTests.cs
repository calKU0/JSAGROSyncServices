using JSAGROSyncServices.Infrastructure.Helpers;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Tiff;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace JSAGROSyncServices.Tests
{
    public class ImageDecoderTests
    {
        private static byte[] Encode(SixLabors.ImageSharp.Formats.IImageEncoder encoder)
        {
            using var image = new Image<Rgb24>(10, 10);
            using var ms = new MemoryStream();
            image.Save(ms, encoder);
            return ms.ToArray();
        }

        [Fact]
        public void SmallPng_IsUpscaled()
        {
            var result = Utils.EnsureImageMinSize(Encode(new PngEncoder()));

            Assert.NotNull(result);
            using var image = Image.Load(result!);
            Assert.True(image.Width >= 400 && image.Height >= 400);
        }

        [Fact]
        public void Tiff_IsNotDecoded()
        {
            // Dekoder TIFF jest wyłączony (podatność w ImageSharp 3.1.x) - obrazek jest pomijany.
            Assert.Null(Utils.EnsureImageMinSize(Encode(new TiffEncoder())));
        }
    }
}
