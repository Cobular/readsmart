#!/usr/bin/env bash
# Redraws the home screen icons from favicon.svg. Needs rsvg-convert (librsvg).
set -euo pipefail
cd "$(dirname "$0")/../src/Readsmart/wwwroot"

# Phones cut their own corners, so these fill the square.
square=$(sed 's/ rx="7"//' favicon.svg)
# Android may crop to a circle. Shrink the drawing, not the background, to stay inside it.
maskable=$(sed -E 's|(<rect[^>]*/>)(.*)</svg>|\1<g transform="translate(16 16) scale(.82) translate(-16.8 -16.5)">\2</g></svg>|' <<<"$square")

mkdir -p icons
rsvg-convert -w 192 -h 192 favicon.svg -o icons/icon-192.png
rsvg-convert -w 512 -h 512 favicon.svg -o icons/icon-512.png
rsvg-convert -w 512 -h 512 <<<"$maskable" -o icons/maskable-512.png
rsvg-convert -w 180 -h 180 <<<"$square" -o icons/apple-touch-icon.png
