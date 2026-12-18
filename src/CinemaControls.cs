using System.Reflection;
using System.Windows;
using System.Windows.Markup;

namespace TwinPlay
{
    internal static class CinemaControls
    {
        private static ResourceDictionary styles;

        public static void Apply(FrameworkElement element)
        {
            if (styles == null)
            {
                using (var xaml = Assembly.GetExecutingAssembly().GetManifestResourceStream("TwinPlay.CinemaControls.xaml"))
                    styles = (ResourceDictionary)XamlReader.Load(xaml);
            }
            if (!element.Resources.MergedDictionaries.Contains(styles))
                element.Resources.MergedDictionaries.Add(styles);
        }
    }
}
