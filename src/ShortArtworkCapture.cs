using System;
using System.IO;
using System.Net;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

namespace TwinPlay
{
    internal sealed class ShortArtworkCapture
    {
        internal const int MaxDimension = 480;
        internal const int MaxBase64 = 112 * 1024;

        public string Jpeg { get; set; }
        public string Title { get; set; }
        public string CoverAddress { get; set; }

        public Task<BitmapImage> DecodeFrame()
        {
            if (string.IsNullOrEmpty(Jpeg) || Jpeg.Length > MaxBase64)
                return Task.FromResult<BitmapImage>(null);
            return Task.Run(() =>
            {
                try
                {
                    using (var stream = new MemoryStream(Convert.FromBase64String(Jpeg)))
                        return Decode(stream);
                }
                catch (FormatException) { return null; }
                catch (IOException) { return null; }
                catch (NotSupportedException) { return null; }
            });
        }

        internal static async Task<BitmapImage> ReadCover(string address)
        {
            Uri url;
            if (address != null && address.StartsWith("//", StringComparison.Ordinal))
                address = "https:" + address;
            if (!Uri.TryCreate(address, UriKind.Absolute, out url) || url.Scheme != Uri.UriSchemeHttps ||
                url.UserInfo.Length != 0 || !url.IsDefaultPort ||
                !(url.Host.EndsWith(".hdslb.com", StringComparison.OrdinalIgnoreCase) ||
                    url.Host.EndsWith(".douyinpic.com", StringComparison.OrdinalIgnoreCase) ||
                    url.Host.EndsWith(".douyincdn.com", StringComparison.OrdinalIgnoreCase) ||
                    url.Host.EndsWith(".byteimg.com", StringComparison.OrdinalIgnoreCase)))
                return null;
            const int maxBytes = 1024 * 1024;
            var request = WebRequest.CreateHttp(url);
            request.AllowAutoRedirect = false;
            request.Proxy = null;
            using (var timeout = new System.Threading.CancellationTokenSource(2800))
            using (timeout.Token.Register(request.Abort))
            {
                try
                {
                    using (var response = (HttpWebResponse)await request.GetResponseAsync())
                    using (var input = response.GetResponseStream())
                    using (var image = new MemoryStream())
                    {
                        if (response.StatusCode != HttpStatusCode.OK || response.ContentLength > maxBytes ||
                            !response.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                            return null;
                        var buffer = new byte[8192];
                        int count;
                        while ((count = await input.ReadAsync(buffer, 0, buffer.Length, timeout.Token)) != 0)
                        {
                            if (image.Length + count > maxBytes)
                                return null;
                            image.Write(buffer, 0, count);
                        }
                        return await Task.Run(() => Decode(image));
                    }
                }
                catch (WebException) { return null; }
                catch (IOException) { return null; }
                catch (OperationCanceledException) { return null; }
                catch (NotSupportedException) { return null; }
                catch (FileFormatException) { return null; }
            }
        }

        private static BitmapImage Decode(MemoryStream stream)
        {
            if (stream.Length == 0)
                return null;
            stream.Position = 0;
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = 640;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
    }
}
