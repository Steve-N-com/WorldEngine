"""Build the offline driving-side grid from Natural Earth 5.1.2 (public domain).
Run from the repository root with Python 3 and the path to the input GeoJSON.
https://github.com/nvkelso/natural-earth-vector/blob/v5.1.2/geojson/ne_10m_admin_0_countries.geojson
Driving conventions checked against https://www.worldstandards.eu/cars/list-of-left-driving-countries/
Codes are Natural Earth ADM0_A3, including separate territories and dependencies.
"""
import gzip
import hashlib
import json
import math
from pathlib import Path
import struct
import sys

LEFT = set("""
AIA ATG AUS BHS BGD BRB BMU BTN BWA VGB BRN CYM IOA COK CYP CYN ESB WSB DMA
TLS SWZ FLK FJI GBR GRD GGY GUY HKG IND IDN IRL IMN JAM JPN JEY KEN KIR LSO
MAC MWI MYS MDV MLT MUS MSR MOZ NAM NRU NPL NZL NIU NFK PAK PNG PCN SHN KNA
LCA VCT WSM SYC SGP SLB ZAF LKA SUR TZA THA TON TTO TCA TUV UGA VIR ZMB ZWE
""".split())
# Avoid inferring a traffic convention for disputed zones or uninhabited lands.
UNKNOWN = set("ATA ATC ATF BJN BRI BRT CLP CNM CSI HMD KAS PGA SCR SER SGS SPI UMI".split())
source = Path(sys.argv[1]).read_bytes()
if hashlib.sha256(source).hexdigest() != "239eec57ac17f100a11e2536cffc56752c318b50ae765b0918ff7aab4ce8f255":
    sys.exit("Expected the pinned Natural Earth 5.1.2 GeoJSON")
rows = [[] for _ in range(18000)]


def cell(degrees, offset):
    return math.ceil((degrees + offset) * 100 - 0.5)


def rasterize(polygon, left):
    # Intersect each row of cell centres with the rings. Even/odd pairs exclude holes.
    hits = {}
    for ring in polygon:
        for (x, y), (u, v) in zip(ring, ring[1:]):
            if y > v:
                x, y, u, v = u, v, x, y
            for row in range(cell(y, 90), cell(v, 90)):
                lon = x + ((row + 0.5) / 100 - 90 - y) * (u - x) / (v - y)
                hits.setdefault(row, []).append(cell(lon, 180))
    for row, cuts in hits.items():
        cuts.sort()
        assert len(cuts) % 2 == 0
        for start, end in zip(cuts[::2], cuts[1::2]):
            if end > start:
                rows[row].append((start, end, left))


for item in json.loads(source)["features"]:
    code = item["properties"]["ADM0_A3"]
    if code in UNKNOWN:
        continue
    geometry = item["geometry"]
    polygons = geometry["coordinates"]
    for polygon in polygons if geometry["type"] == "MultiPolygon" else [polygons]:
        rasterize(polygon, code in LEFT)

# Little-endian row count followed by (first column, exclusive end, left) spans.
output = bytearray()
for row in rows:
    spans = []
    for start, end, left in sorted(row):
        if spans and spans[-1][1] >= start and spans[-1][2] == left:
            start, end = spans[-1][0], max(end, spans[-1][1])
            spans.pop()
        spans.append((start, end, left))
    output.extend(struct.pack("<H", len(spans)))
    for span in spans:
        output.extend(struct.pack("<HH?", *span))
Path("src/WorldEngine.Core/Panel/traffic-side.gz").write_bytes(gzip.compress(output, mtime=0))
