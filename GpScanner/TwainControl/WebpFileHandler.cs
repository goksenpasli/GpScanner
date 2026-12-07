using Extensions;
using PdfiumViewer;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using TwainControl.Properties;
using static Extensions.ExtensionMethods;

namespace TwainControl
{
    public class WebpFileHandler : ILoadFileHandler
    {
        public int GetPageCount(string filename)
        {
            return 1;
        }

        public IEnumerable<PdfCharacterInformation> GetPdfCharacters()
        {
            return null;
        }

        public bool IsValidFile(string filename)
        {
            return Path.GetExtension(filename.ToLowerInvariant()) == ".webp";
        }

        public Task<BitmapFrame> LoadImageAsync(string filename)
        {
            return LoadWebpImage(96, filename);
        }

        public Task<BitmapImage> LoadPdfAsync(string filename, int pageNumber)
        {
            throw new NotImplementedException();
        }

        public Task<IEnumerable<BitmapFrame>> LoadTiffPagesAsync(string filename)
        {
            throw new NotImplementedException();
        }

        public async Task<BitmapFrame> LoadWebpImage(int decodeheight, string filename, bool fullresolution = true)
        {
            return !IsValidFile(filename)
                   ? null
                   : await Task.Run(
                () =>
                {
                    BitmapImage main = (BitmapImage)filename.WebpDecode(fullresolution, decodeheight);
                    BitmapFrame bitmapFrame = Settings.Default.DefaultPictureResizeRatio != 100 ? BitmapFrame.Create(main.Resize(Settings.Default.DefaultPictureResizeRatio / 100d)) : BitmapFrame.Create(main);
                    bitmapFrame.Freeze();
                    return bitmapFrame;
                });
        }

        public Task<IEnumerable<BitmapFrame>> LoadXpsPagesAsync(string filename)
        {
            throw new NotImplementedException();
        }
    }
}
