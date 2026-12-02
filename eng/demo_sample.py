"""Synthetic region layout and staggered status updates."""
import math
import time

MAX_SAMPLE_REGIONS = 16_384
STATUS_INTERVAL = 2
STATUS_COHORTS = 8


class SampleMap:
    def __init__(self, count, clock=time.monotonic):
        self.clock = clock
        self.started = clock()
        width = math.isqrt(count - 1) + 1
        entries = [(1000 + index // width, 1000 + index % width) for index in range(count)]
        max_zoom = max(3, (width - 1).bit_length() + 1)
        positions = set()
        for zoom in range(1, max_zoom + 1):
            span = 1 << (zoom - 1)
            positions.update((zoom, x - x % span, y - y % span) for x, y in entries)
        self.positions = frozenset(positions)
        self.tiles = [dict(z=z, x=x, y=y, file=f"map-{z}-{x}-{y}-objects.png")
                      for z, x, y in sorted(self.positions)]

    def revision(self):
        return int((self.clock() - self.started) // STATUS_INTERVAL)

    @staticmethod
    def state(index, revision):
        # At each tick one eighth of the regions advance. The current state can
        # be computed directly if a browser skips any number of polls.
        changes = (revision + STATUS_COHORTS - 1 - index % STATUS_COHORTS) // STATUS_COHORTS
        online = (index + changes) % 5 != 0
        return {"online": online, "users": (index * 3 + changes) % 9 if online else 0}

    def catalog(self):
        revision = self.revision()
        regions = [dict(tile, name=f"Pelican {tile['x'] - 999}-{tile['y'] - 999}", rating="PG",
                        **self.state(index, revision))
                   for index, tile in enumerate(tile for tile in self.tiles if tile["z"] == 1)]
        return dict(sample=True, title="Pelican Islands", tiles=self.tiles, regions=regions,
                    ocean=None, ringTiles=0, metadataWarning=None, ringWarning=None, sampleRevision=revision)

    def changes(self, previous):
        revision = self.revision()
        regions = []
        if previous != revision:
            for index, tile in enumerate(self.tiles):
                if tile["z"] != 1:
                    break
                state = self.state(index, revision)
                if previous is None or previous > revision or state != self.state(index, previous):
                    regions.append(dict(x=tile["x"], y=tile["y"], **state))
        return {"sampleRevision": revision, "regionChanges": regions}
