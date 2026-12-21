# Change log

## 0.9.0-beta.9

### Roads

- Countries that drive on the left, such as the United Kingdom, Japan, Australia and New Zealand, get left-hand traffic. The side follows the map centre, and you can change it under **Advanced → Roads** before you generate. Choose the same side in **New Game**, or the game reverses one-way streets.
- Roads that crossed each other without a junction are bent apart where there is room. In Istanbul, such crossings went from 48 to 10, and in Auckland from 35 to 6.
- Short mapped underpasses can use a steeper ramp, so they are built as tunnels instead of at street level.
- Divided streets stay two roads where another branch of the street runs between them.
- Paths beside a road are no longer left out as its sidewalk only because the road was moved.

### Panel

- The first step shows what it is working on, and the time estimate appears within the first minute.
- Fences download while the roads are planned, so the first step finishes sooner.

### Known limits

- Some roads still cross without a junction, and junctions in crowded places can be tight.
- The progress bar moves slowly during the first step.

## 0.9.0-beta.8

### Ground and trees

- Desert ground and desert plants are used only where a place is really dry. Coastal Southern California, such as Long Beach, now gets normal ground with dry patches instead of desert.
- Dry cities such as Phoenix keep their desert look. Mapped lawns there stay green.
- Parks get open lawns with spaced trees instead of dense woods.

### Roads and rail

- Divided streets stay two separate roads across short blocks instead of pinching together at each cross street.
- Shallow freeway ramps join the freeway more smoothly.
- Short pieces of railway that were left out between tracks are reconnected.

### Parking lots (trial)

- Each aisle gets its own width, so a lot with a wide road through it is filled with spaces instead of left mostly empty.
- The trial builds up to 280 lots and 96,000 spaces. The saved Import report lists each mapped lot.

### Panel

- You can start from the main menu: **Generate** opens a new map in the editor and starts there.
- The **Go to** box uses the game's own text field, so typing, Backspace and Enter work as expected.

### Known limits

- Some railway tracks still end in a buffer stop where the real line continues through a junction.
- Trees can stand on parking lot pavement.

## 0.9.0-beta.7

### Roads

- Divided streets become one road with a median, instead of two carriageways pinched together at junctions. Highways stay divided.
- Side-by-side raised roads merge into one deck instead of overlapping.
- Roads mapped inside buildings above the ground, such as bus terminal floors, are built raised instead of as tunnels. Nearby streets no longer sink into deep cuts.

### Fences

- One unreadable built-up area no longer removes every fence on the map. Only fences near it are left out.

### Known limits

- Stacked roads inside large buildings can sit closer together than the game allows, and some underground ramps there are left out. The report lists each one.
- Covered rail yards can show as open trenches.

## 0.9.0-beta.6

- The parking trial builds lots a little at a time so large imports stay responsive. It starts with the largest lots and lists anything left out.
- Fences and hedges download more reliably. If part of the map is unavailable, the import keeps what it can download.
- Mild dry places such as coastal Southern California get greener ground and a more varied mix of trees. Cactus and agave are accents in town.

## 0.9.0-beta.5

### New looks

- Mapped rock, scree and tidal-flat ground paint, fences and hedges, and the real sea floor are on by default. Each can be switched off.
- Mapped trees grow at their OpenStreetMap locations. Gardens and mangroves get trees, and dry climates get vegetation better suited to the region.

### Terrain

- National lidar terrain is now the default where available in Japan and the Netherlands. Dutch building and water gaps are filled from the surrounding ground, with a blend into fallback terrain at the coverage edge.
- Light smoothing keeps more low embankments and gentle rises. Where USGS elevation has no coverage, the Import falls back to Copernicus.

### Roads and parking

- Try **Parking lots (trial)** under **Advanced → Roads**. It builds usable parking spaces on mapped surface lots and adds aisles where needed. Rows are straighter and line up across neighbouring aisles.
- Streets can match unequal lane counts in each direction. Where lane counts are missing, short links can take them from the connected street.
- The legacy highway junction merge now respects the 20 m move limit. One Honolulu H201 fallback merge retains a documented 10.8 m sideways move.

### Removed

- The canopy tree preview and Decorative buildings were dropped.
- The Transit stops Layer is held back until it works reliably. Rail and tram tracks are still available.

### Fixes

- Short street links and coastal bridge approaches are more likely to stay connected. Paired through roads at Honolulu's Ward junctions keep their separate approaches.
- The road re-check ignores obstructions that only block the editor and reports what a refused road would hit.

## 0.9.0-beta.4

- Fixed: with port content installed, whole towns were built with harbour
  gate roads instead of streets. Roads that belong to a building are never
  used as streets.
- A steep mountain torrent is carved as a dry bed instead of holding water
  that stood metres deep on the slope and flooded the valley below
  (Lauterbrunnen, Hanalei, Taesch).
- Tight bends are eased, within 10 m of the mapped line, instead of leaving
  a gap in the road; the two ends of a hairpin become one junction.
- The water takes its look from the place: turquoise in the tropics, deep
  blue on hot-summer Mediterranean coasts, murky on maps that are mostly a
  big river, milky in glacier valleys, the fjord look on polar coasts.
  Everywhere else it is unchanged.
- The map theme follows the continent: North American in the Americas,
  European elsewhere.
- The code is now under the GNU General Public License, version 3. Earlier
  versions were released under the MIT licence.

## 0.9.0-beta.3

- Works with Cities: Skylines II 1.7.0. Earlier versions of the mod do not
  load on it.
- Very large maps keep their streets: the game now sizes its own road list,
  so a map such as Surrey, British Columbia at 50% with Everything builds its
  roads across the whole map.
- Doubled roads are made one: the two sides of a divided street whose ends
  were merged, and a service road drawn on top of a street, are built as one
  road. A merged wide street keeps its width; only stretches too short for
  it are narrower.
- Fixed: a railway also mapped as a footpath took the place of the paths
  around it (Volos); it is built as the railway only.
- Fixed: a river with no way out of the map flooded the town below it
  (Victoria, Seychelles). A steep mountain torrent squeezed between roads
  for a long way is left dry instead of flooding the village (Taesch,
  Zermatt).
- Fixed: the terrain around the playable area was left flat on some coasts
  (Newcastle, New South Wales) and on maps well below 100% scale.
- Trial: trees and ground colours follow the climate more closely and use
  the plants added in 1.7.0. Mountain places get the alpine terrain textures
  and places around the Mediterranean Sea the Mediterranean ones.
- Fixed: generating with the game paused. The roads came out far rougher,
  because the game then judged them against stale water, and the Import
  waited without end on its last step, the water check. An Import now sets a
  paused game running, and the water check has a ten second limit.
- Fixed: opening Photo Mode while the mod built roads stalled the Import for
  good. It now carries on, with Photo Mode open or closed.
- New under Advanced, Roads: "Road classes". Build all the roads in Road
  Detail, or any mix of Highways, Arterials, Collectors and Local roads, and
  fill in the rest yourself.
- Much faster: roads, paths and rail are now handed to the game in one step
  instead of piece by piece through its road tool. Building San Francisco's
  roads took most of 23 minutes and now takes seconds; the whole city takes
  about 6 minutes. Every planned piece is built, so none are left out as
  refused; about the same share as before cannot be changed in a city
  without Anarchy.
- The report is more honest about tunnels and bridges: a mapped tunnel that
  comes out as an open cut or at ground level says so, a bridge end left
  raised at a dead end is listed, and a forced road keeps that label.

## 0.9.0-beta.2

- Steep shores meet the water as a smooth line; the jagged steps along cliff
  coasts such as Monaco's are gone. A path at the very foot of a cliff can
  stand higher over the ground than before.
- Generating is faster: frames are no longer held back during an Import, and
  joining roads and paths to roads already built takes far less time on large
  maps.
- The time left follows the pace of the current step, and the estimate before
  you press Generate uses separate rates for small, city-sized and large maps.
- The log of an Import is kept when a file could not be written.

## 0.9.0-beta.1

First public beta, for Cities: Skylines II 1.6.4f1.

- Generate a real place on a new empty map in the Map Editor from a place name
  or coordinates: terrain, the sea, lakes and rivers, roads with bridges, some
  tunnels and street names, traffic lights and signs, roundabouts and turning
  circles, bike lanes, street trees and medians where they are mapped,
  footpaths and cycle paths, surface rail and tram tracks, trees, ground paint,
  natural resources, outside connections and the regional climate.
- A first screen with the place search, three Road Detail choices (Main roads,
  Streets, Everything), the Scale with the real-world width and a suggested
  Scale, a time estimate and the Generate button. Everything else is under
  Advanced, with a tooltip on every option.
- While generating: the current step, step N of M, a progress bar, the time
  elapsed and the time left, and a small bar that stays on screen when the
  panel is closed. Cancel asks first.
- When finished: a short summary per layer of what was built, what is rough and
  what is missing; how many road pieces cannot be changed in a city without the
  Anarchy mod; what to do next; the full Import report; a Go to box for streets,
  landmarks and coordinates; and the known limits of the beta.
- Report a problem: one button makes a zip with the report, the log, the
  settings and the versions, with your Windows user name taken out, and opens a
  pre-filled GitHub issue. Nothing is uploaded by the mod.
- Road Builder is optional. With it installed you can choose its road types;
  such a map then needs Road Builder and World Engine to load.
- Road Detail and the Advanced options are remembered between sessions, and the
  time estimate learns from your own computer.

See [KNOWN_ISSUES.md](KNOWN_ISSUES.md) for the limits of this beta.
