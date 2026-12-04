using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;

namespace StarryUnrealManager.Helpers;

// Fab's mark as vector data, tight to its 19.5 x 19.5 box (from Fab's official 24 x 24 mark). A PathIcon draws it in the
// same pass as the font icons, in the text color of every theme. The PNG BitmapIcon it replaces only showed up once an
// asynchronous decode handed it the image's pixels to recolor, and stayed blank for good when that step failed.
internal static class FabLogo
{
    private const string PathData =
        "M17.719 8.125L8.498 8.125L8.255 9.375L16.972 9.375L16.621 11.161C19.527 7.11 20.4 2.962 18.469 1.031" +
        "C16.255 -1.183 11.126 0.29 6.571 4.285L18.45 4.285L17.719 8.125Z" +
        "M7.142 15.166L1.046 15.166L2.147 9.428C-0.16 13.115 -0.727 16.711 1.031 18.469C3.439 20.876 9.294 18.925 14.109 14.109" +
        "C14.616 13.603 15.091 13.084 15.533 12.56L7.645 12.56L7.142 15.166Z" +
        "M3.134 4.285L6.571 4.285C6.172 4.634 5.779 5.003 5.391 5.391C4.091 6.69 3 8.065 2.147 9.428L3.134 4.285Z";

    // A geometry belongs to one element, so every icon gets its own.
    internal static Geometry Geometry() => (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry), PathData);
}
