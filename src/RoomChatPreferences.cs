using System;
using System.Globalization;
using System.IO;

namespace TwinPlay
{
    internal sealed class RoomChatPreferences
    {
        public const int MinFontSize = 12, MaxFontSize = 24;
        public const int MinLifetime = 3, MaxLifetime = 30;
        public const int MinLimit = 1, MaxLimit = 8;
        private readonly string path;
        public int FontSize = 16;
        public int Lifetime = 8;
        public int Limit = 4;
        public bool Right;
        public double X;
        public double Y = .86;

        public RoomChatPreferences()
        {
            var directory = Environment.GetEnvironmentVariable("TWINPLAY_CHAT_DATA");
            if (string.IsNullOrWhiteSpace(directory))
                directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TwinPlay");
            path = Path.Combine(directory, "chat-display.txt");
            try
            {
                var values = File.ReadAllLines(path);
                if (values.Length != 6)
                    return;
                FontSize = ReadOption(values[0], MinFontSize, MaxFontSize, FontSize);
                Lifetime = ReadOption(values[1], MinLifetime, MaxLifetime, Lifetime);
                Limit = ReadOption(values[2], MinLimit, MaxLimit, Limit);
                Right = values[3] == "right";
                X = ReadPosition(values[4], Right ? 1 : 0);
                Y = ReadPosition(values[5], Y);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        public void Save()
        {
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllLines(temporary, new[]
                {
                    FontSize.ToString(CultureInfo.InvariantCulture), Lifetime.ToString(CultureInfo.InvariantCulture),
                    Limit.ToString(CultureInfo.InvariantCulture), Right ? "right" : "left",
                    X.ToString("R", CultureInfo.InvariantCulture), Y.ToString("R", CultureInfo.InvariantCulture)
                });
                if (File.Exists(path))
                    File.Replace(temporary, path, null);
                else
                    File.Move(temporary, path);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            finally
            {
                try { File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        public static bool TryReadOption(string value, int minimum, int maximum, out int number)
        {
            return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out number) &&
                number >= minimum && number <= maximum;
        }

        private static int ReadOption(string value, int minimum, int maximum, int fallback)
        {
            int number;
            return TryReadOption(value, minimum, maximum, out number) ? number : fallback;
        }

        private static double ReadPosition(string value, double fallback)
        {
            double number;
            return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out number) && number >= 0 && number <= 1
                ? number : fallback;
        }
    }
}
