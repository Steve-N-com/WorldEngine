# Third-party notices

World Engine reuses code or techniques from the projects listed below. Each
entry gives the project's name and link, the files in World Engine that
contain or adapt its code, its licence, and that licence's copyright notice
and full text exactly as the project publishes them. The data the mod ships
or downloads is listed after them, with its licence.

World Engine itself is under the GNU General Public License, version 3 (see
LICENSE). Code under the MIT licence listed below is included under the terms
of its own licence, which the GPL allows.

## Parking Lot Tool and Placemaker (technique only)

- Parking Lot Tool, Paradox Mods 161156, and Placemaker, Paradox Mods 163638;
  both GPL-3.0.
- Used in: `src/WorldEngine.Mod/Bridge/ParkingLotWriter.cs` follows the
  arrangement these mods use to make a parking space usable (the paved area
  owns the stall markings through a carrier entity, and the aisle roads are
  the area's sub-nets). The code is written independently; none of theirs is
  included.

## Real World Maps: Overlay & Builder (cs2-map-overlay)

- Link: https://github.com/carlosfloresortiz/cs2-map-overlay
- Used in:
  - `src/WorldEngine.Core/Search/PlaceSearch.cs` adapts the Nominatim
    search request (`format=jsonv2`, limited result count, identifying
    User-Agent, at most one request per second) and the reading of
    `display_name`, `lat` and `lon` from `MapOverlay/Geocoder.cs`.
  - `src/WorldEngine.Core/Terrain/TerrainSmoothing.cs` adapts the
    detail-preserving smoothing and the separable box blur from
    `MapOverlay/TerrainSmoothing.cs`.
  - `src/WorldEngine.Core/Import/SurroundingsLayer.cs` takes the rule that
    lowers sea outside the playable area (heights under 0.5 m to at most
    -4 m) from `MapOverlay/TerrainBuilder.cs`.
  - `src/WorldEngine.Mod/Bridge/TerrainHeightmapWriter.cs` writes the world
    heightmap with `TerrainSystem.ReplaceWorldHeightmap` after the playable
    heightmap, as `MapOverlay/TerrainBuilder.cs` does.
  - `src/WorldEngine.Core/Water/VectorTileWater.cs` adapts the
    OpenFreeMap vector-tile water reading from `MapOverlay/OsmWater.cs`: the
    Mapbox Vector Tile protobuf decoding of the `water` layer, the class
    mapping (ocean, river and dock, lake and pond; tunnels and intermittent
    water left out) and the even-odd scanline fill onto a cell grid.
    `src/WorldEngine.Core/Import/WaterLayer.cs` adapts the tile-zoom choice
    (highest zoom up to 14 within a tile budget) from the same file.
    `src/WorldEngine.Core/Water/SeaShaping.cs` adapts the sea shaping from
    `MapOverlay/Lakes.cs`: low river areas joining the ocean by flood fill,
    a sea floor deepening with chamfer distance from the shore (2 m at the
    shore, 0.05 m per metre, at most 25 m) and low coastal land squeezed to
    1-2 m. `src/WorldEngine.Mod/Bridge/SeaWriter.cs` follows the water reset
    and sea refill order of `MapOverlay/TerrainBuilder.cs`.
  - `src/WorldEngine.Core/Water/VectorTileWater.cs` also adapts the
    `waterway` layer reading and line clipping from `MapOverlay/OsmWater.cs`.
    `src/WorldEngine.Core/Water/InlandWater.cs` adapts the lake planning from
    `MapOverlay/Lakes.cs` (lake surface from the shoreline ground, carved bed
    deepening from the shore, raised banks, several capped sources per lake,
    small ponds left out) and the river planning from `MapOverlay/Rivers.cs`
    (pieces stitched into runs, path and profile smoothing, one network
    levelled so no river runs uphill, minimum channel width, sources spaced
    along the run, banks and carving). The priority-flood levelling, the
    narrow-canal handling and the report accounting are World Engine's own.
    `src/WorldEngine.Mod/Bridge/WaterSourceWriter.cs` follows the water source
    replacement, the direct water seeding and the faster settling of
    `MapOverlay/TerrainBuilder.cs`.
  - `src/WorldEngine.Core/Trees/WorldCover.cs` adapts the ESA WorldCover
    reading from `MapOverlay/CoverReader.cs`: the 3-degree file naming, the
    HTTP range requests for the header and the internal tiles covering the
    map, the minimal tiled-TIFF header parsing and the zlib inflation.
    `src/WorldEngine.Core/Trees/TreeScatter.cs` follows the jittered grid,
    the per-density spacing (24, 16 and 11 m) and the share of spots left
    empty from `MapOverlay/Trees.cs`; `src/WorldEngine.Core/Import/TreesPlan.cs`
    follows the dominant species per 300 m patch with a minority mixed in,
    and the rotation and age drawn from a per-tree seed, from
    `MapOverlay/TerrainBuilder.cs`. `src/WorldEngine.Mod/Bridge/TreeWriter.cs`
    follows the tree prefab listing (placeholders, dead trees, stumps and
    palms left out) and the tree creation from the prefab archetype with
    Transform, PrefabRef and tree state of `MapOverlay/TerrainBuilder.cs`,
    and `src/WorldEngine.Mod/Import/ImportSystem.Trees.cs` its 4000 trees
    per frame. The capped even thinning, the park and orchard trees and the
    keep-clear areas are World Engine's own.
- Licence: MIT

```
MIT License

Copyright (c) 2026 Carlos Flores

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## Anarchy

- Link: https://github.com/yenyang/Anarchy
- Used in: `src/WorldEngine.Mod/Bridge/PlacementErrorSwitch.cs` adapts the
  technique of `Anarchy/Systems/ErrorChecks/DisableToolErrorsSystem.cs` and
  `EnableToolErrorsSystem.cs`: setting `ToolErrorFlags.DisableInGame` and
  `ToolErrorFlags.DisableInEditor` on the tool error prefabs (`ToolErrorData`
  with `NotificationIconData`) of chosen error types so the game's validation
  ignores them, and clearing them afterwards. World Engine records each
  prefab's original flags and restores them exactly.
- Licence: MIT

```
MIT License

Copyright (c) 2024 yenyang

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## Network Tools (CS2-NetworkTools)

- Link: https://github.com/lucarager/CS2-NetworkTools
- Used in: `src/WorldEngine.Mod/Bridge/RoadSubmissionSystem.cs` adapts the
  shape of the network creation definition (`CreationDefinition` + `Updated` +
  `NetCourse` with two `CoursePos`) from
  `NetworkTools.Mod/Systems/Tools/Utils/NetCourseEmitter.cs`, and the
  technique of joining courses at a shared node by giving them the same
  position within one batch (`Generate/Generators/GridGenerator.cs`).
  `src/WorldEngine.Core/Import/RoadsCleanup.cs` uses the minimum edge length
  rule from `Systems/Tools/Utils/EdgeUtils.cs` (larger of half the road width
  and the minimum edge length, plus 0.16 m, doubled at a connected end).
  `src/WorldEngine.Mod/Bridge/RoadCullPatch.cs` adapts the Harmony
  transpiler of `NetworkTools.Mod/Tests/Utils/LaneCullRoom.cs`: finding the
  `CalculateEntityCountWithoutFiltering(); ldc.i4.6; mul` sizing in
  `TerrainSystem.CullForCascades`, requiring it exactly once, and replacing
  the 6 with 30 in place. The detection of an existing patch, the runtime
  guard and the reporting are World Engine's own.
- Licence: MIT

```
MIT License

Copyright (c) 2024 yenyang

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## Harmony (Lib.Harmony 2.2.2)

- Link: https://github.com/pardeike/Harmony
- Used in: `src/WorldEngine.Mod/Bridge/RoadCullPatch.cs` patches the game with it;
  `0Harmony.dll` from the `Lib.Harmony` package is deployed unchanged beside
  `WorldEngine.dll`.
- Licence: MIT

```
MIT License

Copyright (c) 2017 Andreas Pardeike

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## Köppen-Geiger climate classification maps (Beck et al. 2023)

- Link: https://doi.org/10.6084/m9.figshare.21789074 (file `koppen_geiger_tif.zip`,
  member `1991_2020/koppen_geiger_0p1.tif`)
- Citation: Beck, H. E., T. R. McVicar, N. Vergopolan, A. Berg, N. J. Lutsko,
  A. Dufour, Z. Zeng, X. Jiang, A. I. J. M. van Dijk and D. G. Miralles.
  High-resolution (1 km) Köppen-Geiger maps for 1901-2099 based on constrained
  CMIP6 projections. Scientific Data 10, 724 (2023).
- Used in: `src/WorldEngine.Core/Trees/koppen-geiger-0p1.bin` is the
  1991-2020 map at 0.1 degree, unchanged in its values but stored as
  gzip-compressed run-length rows by `tools/koppen/make_koppen_grid.py`;
  `src/WorldEngine.Core/Trees/KoppenGeiger.cs` reads it to choose the tree
  species weights (`TreeClimate.cs`). The data credits in the panel name it.
- Licence: Creative Commons Attribution 4.0 International (CC BY 4.0),
  https://creativecommons.org/licenses/by/4.0/. Changes: format only (GeoTIFF
  to run-length rows); no values were changed.

## USGS Mineral Resources Data System (MRDS)

- Link: https://mrdata.usgs.gov/mrds/ (WFS service
  `https://mrdata.usgs.gov/services/wfs/mrds`, which states no fees and no
  access constraints)
- Used in: `src/WorldEngine.Core/Resources/MineralRecords.cs` downloads the
  deposit records within the map at Import time, for places in the United
  States, and `src/WorldEngine.Core/Import/NaturalResourcesLayer.cs` turns
  them into ore and oil cells. No data or code is shipped with the mod. The
  data credits in the panel name it.
- Licence: U.S. Geological Survey data, public domain in the United States
  (https://www.usgs.gov/information-policies-and-instructions/copyrights-and-credits);
  credited as "U.S. Geological Survey, Mineral Resources Data System (MRDS)".

## Driving side by map centre

Made with [Natural Earth](https://www.naturalearthdata.com/), Admin 0
Countries at 1:10 million, version 5.1.2. The boundaries are
[public domain](https://www.naturalearthdata.com/about/terms-of-use/).
The offline grid in `src/WorldEngine.Core/Panel/traffic-side.gz` stores only
the driving side of land cells at 0.01 degree resolution. The build tool
`tools/traffic/make_grid.py` records the input version and checksum.
Driving conventions were checked against [World Standards](https://www.worldstandards.eu/cars/list-of-left-driving-countries/).
Small islands, borders and coasts can be approximate. Unclassified cells
leave the player's choice unchanged.

## Map data downloaded while generating

None of this data is shipped with the mod; it is downloaded for the map's area
when the player presses Generate, kept in the mod's cache folder on the
player's computer, and credited in the panel's data credits
(`src/WorldEngine.Core/Panel/PanelTexts.cs`, `Credits`).

### OpenStreetMap (Overpass API and Nominatim)

- Link: https://www.openstreetmap.org/copyright
- Downloaded by: `src/WorldEngine.Core/Providers/OSM/OpenStreetMapTransportProvider.cs`
  (roads, paths, rail and what is mapped on them) and
  `src/WorldEngine.Core/Import/StreetTrees.cs` (mapped street trees), from the
  public Overpass API servers listed in
  `src/WorldEngine.Core/Providers/OSM/OverpassEndpointPool.cs`
  (overpass-api.de first); `src/WorldEngine.Core/Search/PlaceSearch.cs`
  (place search, Nominatim, https://nominatim.openstreetmap.org/, at most one
  request per second, with an identifying User-Agent).
- Fence and hedge tiles in the contiguous United States can also use
  [Overpass at dresel.systems](https://ovp.dresel.systems/) as a backup.
  It serves OpenStreetMap data from [Geofabrik's North America extract](https://download.geofabrik.de/north-america.html).
- Licence: Open Data Commons Open Database License (ODbL) 1.0,
  https://opendatacommons.org/licenses/odbl/1-0/; credited as
  "© OpenStreetMap contributors".

### OpenFreeMap vector tiles (OpenMapTiles schema)

- Link: https://openfreemap.org/ (tiles from https://tiles.openfreemap.org/planet)
- Downloaded by: `src/WorldEngine.Core/Import/WaterLayer.cs` (water, and the
  land use, parks and orchards read by the Ground and Trees Layers; roads when
  the Overpass servers are unavailable).
- Licence: the data is OpenStreetMap data under the ODbL 1.0; credited as
  "OpenFreeMap, © OpenMapTiles, data © OpenStreetMap contributors"
  (https://openmaptiles.org/).

### ESA WorldCover 2021 (v200)

- Link: https://esa-worldcover.org/en/data-access (files from
  https://esa-worldcover.s3.eu-central-1.amazonaws.com/v200/2021/map/)
- Downloaded by: `src/WorldEngine.Core/Trees/WorldCover.cs` (tree cover,
  ground paint and fertile land).
- Licence: Creative Commons Attribution 4.0 International (CC BY 4.0),
  https://creativecommons.org/licenses/by/4.0/; credited as "© ESA WorldCover
  project 2021 / Contains modified Copernicus Sentinel data (2021) processed
  by ESA WorldCover consortium".

### Meta/WRI canopy height v2 (10 m p95)

- [CHMv2 entry on the AWS Open Data Registry](https://registry.opendata.aws/dataforgood-fb-forestsv2/)
- Downloaded by `src/WorldEngine.Core/Trees/CanopyHeight.cs` for offline
  realism measurements. The downloader stores the original byte ranges and
  the score interprets canopy heights of 5 metres or more as tree presence.
- [Creative Commons Attribution 4.0 International](https://creativecommons.org/licenses/by/4.0/).
  Credit: Meta and World Resources Institute (WRI), 2026, Version 2 High
  Resolution Canopy Height Maps (CHMv2). Source imagery for CHM © 2016 Vantor.
  Benchmark data accessed 8 December 2026 (UTC).

### Copernicus DEM GLO-30 and GLO-90

- Link: https://dataspace.copernicus.eu/explore-data/data-collections/copernicus-contributing-missions/collections-description/COP-DEM
  (files from the public mirrors https://copernicus-dem-30m.s3.amazonaws.com
  and https://copernicus-dem-90m.s3.amazonaws.com)
- Downloaded by: `src/WorldEngine.Core/Providers/Copernicus/CopernicusDemTerrainProvider.cs`
  (elevation outside the United States and around the map).
- Licence: the Copernicus DEM licence (free of charge, with attribution);
  credited as "produced using Copernicus WorldDEM-30 and WorldDEM-90 © DLR e.V.
  2010-2014 and © Airbus Defence and Space GmbH 2014-2018 provided under
  COPERNICUS by the European Union and ESA; all rights reserved".

### Geospatial Information Authority of Japan DEM5A

- Source [GSI elevation tiles](https://maps.gsi.go.jp/development/demtile.html)
  and the [GSI tile catalogue](https://maps.gsi.go.jp/development/ichiran.html).
  DEM5A is a 5 m bare-earth model derived from airborne laser surveys.
- Licence [GSI Content Terms](https://www.gsi.go.jp/kikakuchousei/kikakuchousei40182.html)
  apply the Japanese Public Data License 1.0 and specify attribution and
  disclosure of processing. GSI's tile catalogue permits live loading in
  software with attribution. WorldEngine credits the original source
  (Geospatial Information Authority of Japan / 国土地理院) and identifies the
  resampled terrain as a WorldEngine derivative.

### Actueel Hoogtebestand Nederland (AHN) DTM

- Source [Rijkswaterstaat AHN](https://www.rijkswaterstaat.nl/zakelijk/open-data/actueel-hoogtebestand-nederland).
  PDOK serves the national 0.5 m bare-earth model through WCS as `dtm_05m`.
- Licence [CC0 1.0](https://data.overheid.nl/dataset/47567-actueel-hoogtebestand-nederland--ahn--dtm).
  WorldEngine credits AHN / Rijkswaterstaat via PDOK.

### France IGN MNT LiDAR HD

- The [IGN terrain model](https://www.data.gouv.fr/datasets/mnt-lidar-hd) comes
  from classified LiDAR HD data. WorldEngine resamples the mainland France and
  Corsica coverage from Géoplateforme WMS-R,
  `IGNF_LIDAR-HD_MNT_ELEVATION.ELEVATIONGRIDCOVERAGE.WGS84G`.
- [Licence Ouverte / Etalab Open Licence 2.0](https://www.data.gouv.fr/pages/legal/licences/etalab-2-0).
  WorldEngine credits the Institut national de l'information géographique et
  forestière (IGN) and identifies the source catalogue, which lists the update
  date.

### England Environment Agency LIDAR Composite DTM 1 m (2025)

- WorldEngine resamples the raw 1 m bare-earth elevations served by the
  [Environment Agency’s 2025 composite elevation service](https://utility.arcgis.com/usrsvcs/servers/f9c4694d7d5140638536c4afe4119e6d/rest/services/LIDAR/LIDAR_Composite_1m_DTM/ImageServer).
- [Open Government Licence v3.0](https://www.nationalarchives.gov.uk/doc/open-government-licence/version/3/).
  © Environment Agency copyright and/or database right 2025. All rights reserved.
  Contains public sector information licensed under the Open Government Licence v3.0.

### Spain IGN MDT05 (first PNOA coverage)

- The [5 m digital terrain model](https://www.idee.es/csw-codsi-idee/srv/api/records/spaignMDT05)
  is mostly derived from PNOA LiDAR. WorldEngine resamples the IDEE WCS
  `Elevacion4258_5` coverage, which serves heights in whole metres.
- [IGN terms compatible with CC BY 4.0](https://www.ign.es/web/politica-datos).
  The [Spanish National Cartographic System credit](https://www.scne.es/tablaProductos.php)
  for the derivative is “Obra derivada de MDT05-cob1 2008-2015 CC-BY 4.0 scne.es”.

### Norway Kartverket national detailed elevation model

- WorldEngine resamples the bare-earth DTM of the
  [Nasjonal detaljert høydemodell](https://www.kartverket.no/geodataarbeid/nasjonal-detaljert-hoydemodell/)
  served by the Høydedata ImageServer for mainland Norway.
- [Kartverket terms, CC BY 4.0](https://www.kartverket.no/en/api-and-data/terms-of-use).
  Credit ©Kartverket, Nasjonal detaljert høydemodell, via [Høydedata](https://hoydedata.no).

### North Rhine-Westphalia Geobasis NRW DGM1

- WorldEngine resamples the [airborne lidar-derived 1 m terrain model](https://www.bezreg-koeln.nrw.de/geobasis-nrw/produkte-und-dienste/hoehenmodelle/digitale-gelaendemodelle/digitales-gelaendemodell)
  from the official WCS coverage `nw_dgm`.
- [Datenlizenz Deutschland – Zero – Version 2.0](https://www.govdata.de/dl-de/zero-2-0).
  WorldEngine credits Geobasis NRW / Bezirksregierung Köln.

### USGS 3D Elevation Program (3DEP)

- Link: https://www.usgs.gov/3d-elevation-program/about-3dep-products-services
  (service https://elevation.nationalmap.gov/arcgis/rest/services/3DEPElevation/ImageServer)
- Downloaded by: `src/WorldEngine.Core/Providers/USGS/Usgs3DepTerrainProvider.cs`
  (elevation in the United States).
- Licence: U.S. Geological Survey data, public domain in the United States;
  credited as "USGS 3D Elevation Program (3DEP)".

### NOAA Continuously Updated Digital Elevation Model (CUDEM)

- Source: NOAA National Centers for Environmental Information,
  [CUDEM 1/9 arc-second bathymetric-topographic tiles](https://www.ncei.noaa.gov/access/search/datasets/continuously-updated-digital-elevation-model/),
  served by the [NCEI DEM Global Mosaic](https://gis.ngdc.noaa.gov/arcgis/rest/services/DEM_mosaics/DEM_global_mosaic/ImageServer).
- Licence: NOAA-produced CUDEM data is public domain in the United States under the
  [NCEI Open Data Policy](https://www.ncei.noaa.gov/sites/default/files/2023-12/NCEI%20PD-10-2-02%20-%20Open%20Data%20Policy%20Signed.pdf).
  World Engine credits NOAA NCEI and uses only the named CUDEM 1/9 arc-second
  NAVD 88 tiles from the mosaic.
- Use: downloaded on demand for the sea-floor preview, sampled into the
  surroundings and limited to the mapped ocean and the game's height range.

### EMODnet Digital Bathymetry (DTM 2024)

- Source: EMODnet Bathymetry Consortium, [EMODnet Digital Bathymetry (DTM 2024)](https://doi.org/10.12770/cf51df64-56f9-4a99-b1aa-36b8d7b743a1),
  [Bathymetry WCS](https://ows.emodnet-bathymetry.eu/wcs), layer
  `emodnet__mean`, elevations referenced to Lowest Astronomical Tide.
- Licence: [Creative Commons Attribution 4.0 International](https://creativecommons.org/licenses/by/4.0/).
  EMODnet created the DTM and the EU owns it. See the
  [EMODnet terms of use](https://emodnet.ec.europa.eu/en/terms-use-emodnet-online-services-data-and-data-products).
  The source is for non-navigational use.
- Changes: World Engine resamples the grid and applies it only within the
  mapped ocean, below the original shelf and within the game's height range.

### EC JRC Global Surface Water Occurrence v1.5

- [Official JRC data access](https://global-surface-water.appspot.com/download).
  WorldEngine records byte ranges of the 1984–2024 Landsat-derived
  Occurrence GeoTIFF from the [JRC-listed distribution](https://s3.waw4-1.cloudferro.com/swift/v1/global-surface-water/)
  for the offline inland-water comparison.
- Licence: Copernicus Programme data, free to use with acknowledgement.
  Source: EC JRC/Google. Cite Pekel, Cottam, Gorelick and Belward,
  “High-resolution mapping of global surface water and its long-term changes,”
  Nature 540, 418–422 (2016), [doi:10.1038/nature20584](https://doi.org/10.1038/nature20584).

### NASA POWER

- Link: https://power.larc.nasa.gov/ (API
  https://power.larc.nasa.gov/api/temporal/monthly/point; terms in the registry
  entry https://registry.opendata.aws/nasa-power/)
- Downloaded by: `src/WorldEngine.Core/Import/ClimateLayer.cs` (monthly
  temperature and rainfall normals 1991-2020).
- Licence: NASA open data, free to use without restrictions; credited as
  "NASA Langley Research Center Prediction Of Worldwide Energy Resources
  (POWER) project".

The USGS Mineral Resources Data System is listed above.
