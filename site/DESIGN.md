# KeeFetch website design

## Direction and source

The owner-selected `KeeFetch-little-machine-source.zip` replaces the earlier
PR12 visual direction. Preserve its warm squared panels, fine paper grid,
violet mechanical illustration and angular KeeFetch wordmark. The machine is
an explicitly labeled local illustration. Its shutter carries the official KeeFetch app icon at rest and the native download-command icon during a fetch. Each scan reveals the matching website mark.

The product screenshots are real, unaltered KeePass captures and open at full
size. Six cover the core product: first-run setup, the results window, fetched
icons, and the Overview, Providers and Downloads settings tabs. The results
window was captured from 1.4.1 and the other five from 1.4. The homepage shows
only the results window. `getting-started.html` shows all six, seven supporting
1.4 captures and links to the three MP4 walkthroughs.

The seven-page site shares one header, footer, theme preference and navigation.
The six guide pages use a quieter heading scale and readable line lengths.
Hosting remains GitHub Pages under `/KeeFetch/`.

## Typography and composition

Use system sans-serif fonts, with a monospace face for small labels and code.
Body text starts at 16px; controls and secondary copy stay readable at 14px or
larger. `assets/css/site.css` supplies the selected design, `project.css` supplies
the shared documentation and screenshot layouts, and `motion.css` owns animated
scene details. Light paper is #f4f1e9, ink #201b25 and accent #6b35c2. Dark paper
is #18151d, ink #f5f0f9 and accent #c4a3fa. Use the defined tokens in both themes.

The homepage runs in this order: the large wordmark and literal intro beside the
icon workshop, the native results window, the two generated profiles side by
side with where domains can go, installation with checksum verification, and
contribution links. One release-notes link sits under the header on every page.
Screenshot walkthroughs belong in `getting-started.html`; the five discovery
steps belong in `profiles.html`. Do not repeat either on the homepage.

Guide screenshots form a two-column grid on desktop and a single column on
mobile. Do not alter screenshot pixels, crop away outcomes or present the
31-entry demo run as a benchmark.

Get KeeFetch is the filled action in the hero. Run machine is outlined so it
stays secondary. The footer carries a small "Made by tzii" credit linked to
https://tzii.github.io/.

## Interaction and fallback

The 4.9-second animation runs once when visible. Run machine replays it;
Pause/Resume keeps its exact pose; Motion off and system reduced motion settle
immediately. One frame loop owns all mechanical parts. Hidden/offscreen/print
states stop unnecessary work. Before/With KeeFetch is also usable without
motion. The machine is the only scripted animation on the site; do not add
entrances or traces elsewhere. Its caption is the only written status, so do
not add a second counter or completion label.

No JavaScript is required for content, links, screenshots or profile details.
Theme follows the system until overridden; Use system theme clears that choice.
Denied storage falls back to memory. Navigation collapses at 1152px, with a
matching JavaScript media query. Escape closes it and restores trigger focus.
Keep keyboard targets at least 44px high, and preserve forced-color outlines.

## Product boundaries and checks

`data/release.json` owns the stable 1.4.1 URLs, the PLGX checksum and the
checksum manifest URL. `data/profiles-v1.4.json` is the checksum-bound export
and owns the two managed 1.4 profile policies. Captions name the KeeFetch
version for the results and first-run captures.
Keep detailed study limitations on benchmarks.html and privacy caveats on
privacy.html. Use local SVGs and retain their Simple Icons license files.

Run the static gates, `eng/test-site-browser.py` and `eng/test-site-machine.py`
against the actual built site over HTTP under `/KeeFetch/`. CI covers Chromium,
Firefox and WebKit. Inspect real screenshots in light/dark, phone/desktop,
200% text and no-JavaScript modes. Retain axe incomplete findings as well as
violations; automated passes are not full WCAG or physical-device certification.
