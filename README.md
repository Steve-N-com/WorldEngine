# World Engine

World Engine is a mod for the Cities: Skylines II Map Editor that builds a real
place on a new empty map. You type a place name or coordinates and press
Generate; the mod downloads open map data for that place and builds its
terrain, water, roads and street names, paths, rail and tram tracks, trees,
ground paint, fences and hedges, and natural resources as well as the game allows.

This is a beta, version 0.9.0-beta.9. Read [KNOWN_ISSUES.md](KNOWN_ISSUES.md)
before you rely on a result.

## What you need

- Cities: Skylines II 1.7.0f1, the version this beta was built and tested on.
- A new empty map in the Map Editor. Generating cannot be undone, and the mod
  will not generate on a map that already has roads or trees.
- An internet connection while generating: the map data is downloaded then.

No other mod is needed.

## Generate a place

1. Start the Map Editor with a new map, or stay on the main menu. From the main
   menu, **Generate** opens a new map in the editor and starts there.
2. Press the **World Engine** button near the top right of the screen to open
   the panel.
3. In the box that says "Place name or coordinates", type a place name, or a
   latitude and longitude such as `38.5449, -121.7405`, and press **Search**.
   Pick the right result from the list. The panel shows the place it will use
   ("Place: ..."). Coordinates work even when the name search is unavailable.
4. Choose a **Road Detail**:
   - Main roads: motorways and main roads only; the fastest.
   - Streets: main roads and streets, without driveways and parking aisles.
     This is the default.
   - Everything: every road, with driveways, parking aisles and tracks; the
     slowest.
5. Check the **Scale**. It starts at 1:1 (100%), which keeps real distances,
   and the panel shows the real-world width the map covers. After you pick a
   place the panel shows "Checking this place..." and may then show
   "Suggested: N%" with a **Use** button. The suggestion is advice: a larger
   Scale gives fewer rough roads but shows less of the place and flatter
   terrain. Hover over it to see why it is suggested. You do not have to wait
   for the check.
6. Read the time estimate ("Estimated time: about N minutes") and press
   **Generate**.

While it works the panel names the current step and its number ("Step N of M:
Building roads"), with a progress bar, the time elapsed and the time left. You
can close the panel and look around; a small bar with the step and the time
left stays on screen. **Cancel** asks first: a stopped map is left partly built
and cannot be continued.

The time estimate learns from how fast your own computer ran earlier
generations. Those timings stay on your computer.

## Advanced

The **Advanced** section, closed at first, holds the other options:

- Area: the exact latitude and longitude, and a Scale stepper from 25% to 400%.
- What to build: one checkbox per layer (for example Terrain, Water, Roads,
  Road Names, Paths, Rail, Trees, Natural Resources), so you can leave parts
  out.
- Look: tree density, terrain smoothing, mapped rock, scree and tidal flats,
  and the real sea floor.
- Roads: **Left-hand traffic** follows the map centre. Check it near borders
  and coasts. If the country is unknown, the box keeps its current value.
  You can change it until you generate the map. Choose the same side in
  **New Game** to keep one-way streets pointing the right way.
  **Parking lots (trial)** adds usable parking spaces and aisles to
  mapped surface lots. "Use Road Builder roads" is shown when the Road
  Builder mod is installed (see below).
- Developer: switches used for testing. The defaults suit players.

Every option has a tooltip. The place, Scale and driving side belong to the
map. World Engine remembers Road Detail and the other Advanced options
between game sessions.

## When it has finished

The panel shows a short summary per layer: what was built, what is rough and
what is missing. "Rough" means a road the game would normally refuse to place
(too steep, overlapping another road, or bent back on itself) that the mod
built anyway so the road network stays whole.

It also shows how many road pieces you cannot change in a city without a mod
such as Anarchy, and a **Go to** box that moves the camera to a street, a
landmark or coordinates inside the generated area.

Then, as the panel says under "What to do next":

1. Name the map.
2. Save it.
3. Find it under New Game, Custom Maps.

**Open report folder** opens the folder with the full Import report, which
lists every feature that was built, simplified, built rough or left out, with
the reason.

## Report a problem

Press **Report a problem** on the finished screen. The panel lists the files
the report zip will hold: the Import report, the World Engine log of the last
generation, the settings, the mod and game versions and the names of your
enabled mods. Your Windows user name is taken out of every path. Press
**Create report**: the mod saves the zip, opens its folder and opens a new
GitHub issue in your browser with the place, settings and versions filled in.
Describe what went wrong and attach the zip. The mod uploads nothing itself.

Issues: <https://github.com/Aelerity/WorldEngine/issues>

## Road Builder (optional)

World Engine works without any other mod and uses the game's own road types by
default. If the Road Builder mod is installed, Advanced, Roads offers "Use
Road Builder roads". Some streets then get Road Builder road types that match
the real road better. A map built with them needs both Road Builder and
World Engine to load, so everyone you share it with needs both mods too. Leave
the option off to share a map more widely.

## Files on your computer

The mod keeps its settings, its timings, downloaded data and the Import reports
in a `WorldEngine` folder inside the game's own data folder
(`AppData\LocalLow\Colossal Order\Cities Skylines II`).

## How it was made

World Engine was built with AI assistance: most of its code and documents were
written with AI coding assistants, directed and tested in the game by the
author.

## Data sources and licences

World Engine downloads its map data while generating. It ships one data file,
the climate zone map. The data keeps its own licences:

| Data | Used for | Licence |
|---|---|---|
| [OpenStreetMap](https://www.openstreetmap.org/copyright), © OpenStreetMap contributors, downloaded from public Overpass API servers | Roads, paths, rail, road names, traffic controls, mapped street trees | [ODbL 1.0](https://opendatacommons.org/licenses/odbl/1-0/) |
| [Nominatim](https://nominatim.openstreetmap.org/) place search, on OpenStreetMap data | Place search, Go to | ODbL 1.0 |
| [OpenFreeMap](https://openfreemap.org/) vector tiles, © [OpenMapTiles](https://openmaptiles.org/), data © OpenStreetMap contributors | Water, land use, parks and orchards; roads when the Overpass servers are unavailable | ODbL 1.0 (data) |
| [ESA WorldCover 2021](https://esa-worldcover.org/en/data-access): © ESA WorldCover project 2021 / Contains modified Copernicus Sentinel data (2021) processed by ESA WorldCover consortium | Tree cover, ground paint, fertile land | [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/) |
| [Copernicus DEM GLO-30 and GLO-90](https://dataspace.copernicus.eu/explore-data/data-collections/copernicus-contributing-missions/collections-description/COP-DEM): produced using Copernicus WorldDEM-30 and WorldDEM-90 © DLR e.V. 2010-2014 and © Airbus Defence and Space GmbH 2014-2018 provided under COPERNICUS by the European Union and ESA; all rights reserved | Elevation outside the United States and around the map | Copernicus DEM licence: free use with this notice |
| [USGS 3D Elevation Program (3DEP)](https://www.usgs.gov/3d-elevation-program/about-3dep-products-services) | Elevation in the United States | Public domain |
| [USGS Mineral Resources Data System (MRDS)](https://mrdata.usgs.gov/mrds/), U.S. Geological Survey | Ore and oil deposits in the United States | Public domain |
| [NASA POWER](https://power.larc.nasa.gov/), NASA Langley Research Center | Climate: monthly temperature and rainfall | Open data without restrictions ([registry entry](https://registry.opendata.aws/nasa-power/)) |
| [Köppen-Geiger maps 1991-2020](https://doi.org/10.6084/m9.figshare.21789074), Beck, H. E. et al., Scientific Data 10, 724 (2023); shipped with the mod, converted to run-length rows | Choice of tree species | [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/) |

The panel shows these credits under "Show credits". A map you save holds data
derived from these sources, under their licences. See
[THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) for the national lidar and
measured sea-floor data, including GSI Japan, AHN via PDOK, NOAA NCEI and EMODnet.

## Licence

The code is under the GNU General Public License, version 3; see
[LICENSE](LICENSE). Versions up to 0.9.0-beta.3 were released under the MIT
licence. Code and techniques adapted from other open-source projects are
credited in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).

To build the mod from source, see [docs/DEVELOPING.md](docs/DEVELOPING.md).
