"""Civilopedia icons of the League modes' units that have art of their own
(ArtGen/units catalog/league_*.py, civ3art.MOD_UNIT_ORIGINALS).

These units share their Civilopedia entries with stock units in the mods'
rules (QC's Teutonic Knight is PRTO_Knight), so each icon is made under
its art name, like units_modern.py does:
Art/Civilopedia/Icons/Units/<art name, as a file stem>_large.png and _small.png.

    python ArtGen/civilopedia_icons/units_league.py
"""
import json
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import common as C  # noqa: E402

# Art name -> the backdrop it is shown on.
UNITS = {
    'Partisans': 'Land', 'Roughrider': 'Land', 'Special Forces': 'Land', 'Teutonic Knight': 'Land',
    'Japanese Rifleman': 'Land', 'Hojo General': 'Land', 'Wildcat': 'Air', 'Japanese Warship': 'Sea',
}


# Units whose icon is their picture on the map (the units3d art, which is
# better than the ArtGen/units model): art name -> its size on the icon.
FROM_GAME = {'Hussar': 1.1}


def from_game(art, scale):
    """(large, small) icons: the unit's first standing frame, facing
    southwest, on the land backdrop."""
    import numpy as np
    import units
    from PIL import Image
    folder = os.path.join(C.REPO, 'C7', 'ModernArt', 'Art', 'Units', art)
    with open(os.path.join(folder, art + '.json'), encoding='utf-8') as f:
        meta = json.load(f)
    flic = meta['actions']['DEFAULT']
    w, h = (2 * v for v in meta['flics'][flic]['size'])
    base, tint = (np.asarray(Image.open(os.path.join(folder, flic + s + '.png')).convert('RGBA').crop((0, 0, w, h)))
                  for s in ('', '_tint'))
    sprite = C.to_image(units.tinted(base, tint, units.DEFAULT_TINT if not isinstance(units.DEFAULT_TINT, str)
                                     else C.hex_rgb(units.DEFAULT_TINT)))
    out = []
    for n, fill in ((C.LARGE, scale), (C.SMALL * 2, scale * 1.15)):
        k = n * fill / w
        pic = sprite.resize((round(w * k), round(h * k)), Image.LANCZOS)
        layer = Image.new('RGBA', (n, n), (0, 0, 0, 0))
        layer.paste(pic, ((n - pic.width) // 2, round(n * 0.52 - pic.height / 2)))
        img = C.over(C.to_float(layer), units.backdrop('land', n, sum(map(ord, art))))
        img[..., :3] = C.frame_edges(img[..., :3])
        out.append(img)
    large, small2 = out
    return large, C.sharpen(C.downsample(small2, 2), 0.35, 0.5)


def stem(art):
    return C.file_stem(art)


def main():
    import units
    items = []
    for art, category in UNITS.items():
        proto = {'civilopediaEntry': 'PRTO_' + stem(art), 'categories': [category],
                 'art': {'mainArt': {'defaultName': art}}}
        large, small = units.make(proto)
        print(*C.save_icon('Units', stem(art), large, small))
        items.append((stem(art), large, small))
    for art, scale in FROM_GAME.items():
        large, small = from_game(art, scale)
        print(*C.save_icon('Units', stem(art), large, small))
        items.append((stem(art), large, small))
    print('preview:', C.contact_sheet('Units_league', items, cols=8))


if __name__ == '__main__':
    main()
