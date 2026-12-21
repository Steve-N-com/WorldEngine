# Known issues

These are the limits of World Engine 0.9.0-beta.9 that you will meet. The
numbers come from measured runs on the places named; other places will differ,
and none of them is a promise.

In this page, and in the panel, a **rough** road is one the game would normally
refuse to place, because it is too steep, overlaps another road or bends back
on itself, and that the mod built anyway so the road network stays whole. The
full Import report calls these roads "Forced".

## Generating cannot be undone

There is no undo. Generate only on a new empty map: the mod will not start on a
map that already has roads or trees. If you cancel, the map is left partly built
and cannot be continued; start again on a new map, and do not save the partly
built one if you do not want it.

## Some roads cannot be changed in a city without Anarchy

About a tenth of the road pieces the mod builds cannot be changed in a city
without a mod such as Anarchy. The game rejects edits to roads it considers too
close together or misshapen, and that also affects the roads that meet them:
you cannot join a road or a pipe to them without rebuilding them or using
Anarchy.

This was measured on San Francisco: in our runs between about 10 and 12 percent
of the built road pieces, for example 2,599 of 25,809 at Road Detail
Everything and Scale 120%. The finished screen shows the figure for your own
map ("Roads you can't change in a city without the Anarchy mod: N of M (P%)").

## Steep cities with stacked interchanges come out rough

Where motorways and ramps cross over each other on steep ground, many roads
come out rough. On Chongqing about 13 percent of the roads were rough.
In very dense places such as Chongqing, one end of a raised road can still
move a long way onto a merged deck.

One freeway merge in Honolulu can move a road end 10.8 m sideways.
The Import report names this exception when it occurs.

## Tunnels are partial

Some tunnels are built and others are not. The Import report lists the roads
that were left out or built rough.

Roads stacked inside large buildings, such as bus terminal floors, can sit
closer together than the game allows, and some underground ramps there are
left out. Covered rail yards can show as open trenches.

## Rail is weak in dense cities

Surface railway and tram tracks are built, but in dense city centres expect
gaps and rough pieces. Some tracks end in a buffer stop where the real line
continues through a junction. The Transit stops Layer is held back for this beta.
Stations and subway lines are also unavailable.

## Cliffs show the game's own rock colour

Steep slopes are painted with the game's standard rock texture, not with the
colour of the real rock.

## A large city takes a long time

Generating a large city takes 10 to 35 minutes, depending on the place, the
Road Detail and your computer. The panel shows an estimate before you start and
the time left while it works.

## Parking lots are still a trial

The trial starts with the largest mapped lots. It builds up to 280 lots and
96,000 spaces, with up to 1,500 spaces per lot. The saved Import report lists
each mapped surface lot and explains why any were left out. Trees can stand on
the lot's pavement.

## Choose the same traffic side in New Game

The traffic side follows the map centre. Near borders and coasts it can be
wrong, so check **Left-hand traffic** under **Advanced → Roads** before you
generate. When you start a city on the map, choose the same side in **New
Game**. With the other side, the game reverses the mapped one-way streets.

## Other limits

- Some roads still cross each other without a junction, and junctions in
  crowded places can be tight. The Import report names the crossings.
- Maps built with "Use Road Builder roads" need Road Builder and World Engine to
  load. The option is off by default.
- The place name search needs its server; when it is unavailable, type
  coordinates instead.
- The panel is in English only.
