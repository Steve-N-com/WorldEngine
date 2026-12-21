# Paradox Mods page text

The text for the mod's page on Paradox Mods, version 0.9.0-beta.9. The short
description is also `ShortDescription` in
`src/WorldEngine.Mod/Properties/PublishConfiguration.xml`; its
`LongDescription` holds the longer description with the known limits and how
to report a problem.

## Short description

Type a real place, press Generate, and get a map of it: terrain, water, roads, rail, trees and street names from open map data. Beta.

## Longer description

World Engine builds a real place as a Cities: Skylines II map. Open the Map
Editor on a new empty map, type a place name or coordinates, and press
Generate. The mod downloads open map data for that place and builds it. When
it has finished you name the map, save it, and start a city on it from New
Game, Custom Maps.

What it generates:

- Terrain from real elevation data, including national lidar where available in Japan and the Netherlands, and measured sea-floor depths where available.
- Water for the sea, lakes and rivers.
- Roads in their real layout: highways and ramps, streets, bridges, some tunnels, roundabouts, turning circles, traffic lights and signs.
- Left-hand traffic in countries that drive on the left. Choose the same side in New Game.
- Real street names on the roads.
- Rail and tram tracks, pedestrian paths, and outside connections at the map edge.
- Trees where the real forests, parks and street trees are, in species that fit the place's climate.
- Ground paint, including mapped rock, scree and tidal flats, and mapped fences and hedges outside built-up blocks.
- The place's climate and natural resources.

Try **Parking lots (trial)** under **Advanced → Roads** to add parking spaces
and drive aisles to mapped surface lots. On large maps it starts with the
largest lots it can connect to roads. The Import report lists how many were
left out.

Buildings, zoning and stations are outside this beta's scope. The Transit stops
Layer is held back until it works reliably.

This is a beta, and the roads are not perfect. Real road networks are
complicated and the game is strict about what it accepts. Most roads come out
right, but expect to fix some by hand:

- Some junctions, ramps and interchanges come out rough, most of all in steep cities with stacked highways.
- Some roads are missing, tunnels are partial, and rail is weak in dense city centres.
- About a tenth of the built road pieces cannot be changed in a city without a mod such as Anarchy.
- Generating cannot be undone and needs a new empty map. A large city takes 10 to 35 minutes, sometimes longer.

The finished screen tells you, per layer, how much was built, how much is
rough (built even though the game would normally refuse the shape) and how
much is missing on your map.

Road Builder is supported, not required. World Engine needs no other mod, and
by default it uses only the game's own roads, so the map loads without World
Engine installed. If you have Road Builder, you can turn on "Use Road Builder
roads" under Advanced: streets are then built with road types that match the
real road more closely. A map made that way needs Road Builder and World
Engine to load.

How to use it:

1. Start the Map Editor with a new map and press the World Engine button (top right).
2. Search for a place and pick a result, or type coordinates.
3. Choose Main roads, Streets or Everything. The panel suggests a Scale that suits the place and estimates the time.
4. Press Generate. The panel shows the step, a progress bar and the time left.
5. When it has finished: name the map, save it, and find it under New Game, Custom Maps.

Every other option is under Advanced.

To report a problem, press Report a problem on the panel's finished screen: it makes a zip and opens a pre-filled GitHub issue; attach the zip. Nothing is uploaded for you.

Map data: © OpenStreetMap contributors (ODbL), OpenFreeMap and OpenMapTiles,
ESA WorldCover (CC BY 4.0), Copernicus DEM, USGS 3DEP and MRDS, NASA POWER, and
the Köppen-Geiger maps of Beck et al. (CC BY 4.0). The full credits are in the
panel and in the README. National elevation comes from GSI Japan and AHN /
Rijkswaterstaat via PDOK. Measured sea-floor data comes from NOAA NCEI and
EMODnet. Code under the GPL-3.0 licence. Built with AI assistance.

Source code: https://github.com/Aelerity/WorldEngine

The full list of limits is in KNOWN_ISSUES.md: https://github.com/Aelerity/WorldEngine/blob/main/KNOWN_ISSUES.md
