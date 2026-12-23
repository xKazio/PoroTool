// Discord image overrides for the "skin" image mode.
using System;

namespace PoroTool
{
    static partial class DataDragon
    {
        // Original (legacy) Muay Thai Lee Sin splash art (1215x717), cropped by
        // the wiki's image service to the square right part where Lee Sin is,
        // because Discord center-crops the large image to a square.
        private const string OldMuayThaiLeeSin =
            "https://static.wikia.nocookie.net/lolesports_gamepedia_en/images/9/9f/Skin_Splash_Muay_Thai_Lee_Sin.jpg/revision/latest/window-crop/width/512/x-offset/498/y-offset/0/window-width/717/window-height/717?cb=20191209210914";

        static partial void OverrideSkinTile(long skinId, ref string url)
        {
            // Matching on the tile also covers Muay Thai's chromas.
            if (skinId == 64004 ||
                (url != null && url.EndsWith("/leesin/skins/skin04/images/leesin_splash_tile_4.jpg", StringComparison.OrdinalIgnoreCase)))
                url = OldMuayThaiLeeSin;
        }
    }
}
