"""Build the second field-prop set from metre-scale rings with shared vertices."""
import argparse
import base64
import random
import hashlib
import json
import math
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PROFILE = 'field-props-v2'


class Mesh:
    def __init__(self, kind):
        self.kind = kind
        self.points = []
        self.colors = []
        self.indices = []
        self.lid_vertices = set()

    def vertex(self, point, rgb, shade=1):
        self.points.append(point)
        self.colors.extend([round(c * shade, 5) for c in rgb] + [1])
        return len(self.points) - 1

    def bridge(self, lower, upper):
        for i in range(len(lower)):
            j = (i + 1) % len(lower)
            self.indices.extend([lower[j], lower[i], upper[i], lower[j], upper[i], upper[j]])

    def cap(self, loop, center, top):
        for i, a in enumerate(loop):
            b = loop[(i + 1) % len(loop)]
            self.indices.extend([center, b, a] if top else [center, a, b])

    def encode(self):
        normals = [[0., 0., 0.] for _ in self.points]
        for i in range(0, len(self.indices), 3):
            indices = self.indices[i:i+3]
            a, b, c = (self.points[v] for v in indices)
            u, v = [[q[k] - a[k] for k in range(3)] for q in (b, c)]
            face = [u[1]*v[2]-u[2]*v[1], u[2]*v[0]-u[0]*v[2], u[0]*v[1]-u[1]*v[0]]
            for index in indices:
                for k in range(3):
                    normals[index][k] += face[k]
        # Project into the two halves of a shared atlas, padded for mip sampling.
        def uv(index, point):
            x,y,z = point
            if self.kind == 'Sandbag':
                return (.25 + .227*(x+.12*z), .05+.82*y+.095*z)
            if index in self.lid_vertices:
                return (.75 + .61*x, .52 + .28*z)
            return (.75 + .54*(x+.19*z), .035+.77*y+.04*z)
        coords = [round(n,7) for i,point in enumerate(self.points) for n in uv(i,point)]
        return dict(kind=self.kind, uv=coords, positions=[round(c, 7) for p in self.points for c in p],
                    normals=[round(c / math.hypot(*n), 7) for n in normals for c in n],
                    colors=self.colors, triangles=self.indices)


def sandbags():
    mesh = Mesh('Sandbag')
    tones = [(.43,.33,.18), (.50,.391,.235), (.342,.321,.18), (.415,.35,.22)]
    # Eight perimeter points describe pinched corners and wider fabric panels.
    contour = [(1,.51), (.69,1), (-.69,1), (-1,.51), (-1,-.51), (-.69,-1), (.69,-1), (1,-.51)]
    for row, count in enumerate((3,2,3)):
        for col in range(count):
            x = -1 + (2*col+1)/count
            base = row*.3
            color = tones[(col+2*row) % len(tones)]
            rings = []
            for level, width, depth, height, shade in [(0,.88,.84,.006,.78),(1,1,1,.145,1),(2,.89,.83,.294,1.08)]:
                ring = []
                for i, (px,pz) in enumerate(contour):
                    crease = .018 * math.sin(i*2.1+row+col) + (.025 if abs(px)==1 else 0)
                    y = height + (crease if level==1 else -.2*abs(crease) if level==2 else 0)
                    ring.append(mesh.vertex((x+px*width/count,base+y,pz*depth*.35),color,shade))
                rings.append(ring)
            mesh.bridge(rings[0],rings[1])
            mesh.bridge(rings[1],rings[2])
            mesh.cap(rings[0],mesh.vertex((x,base,0),color,.7),False)
            mesh.cap(rings[2],mesh.vertex((x+.025*math.sin(row+col),base+.3,.015),color,1.12),True)
            # The diagonal binding follows the front face of each sack.
            a,b = (mesh.points[rings[1][i]] for i in (2,1))
            seam = [.26,.206,.115]
            corners = [mesh.vertex((px,py+dy,.35001),seam,shade)
                       for (px,py,_),dy,shade in ((a,-.003,1),(b,-.003,1),(b,.004,1.35),(a,.004,1.35))]
            mesh.indices.extend([corners[0],corners[1],corners[2],corners[0],corners[2],corners[3]])
    return mesh


def drum():
    mesh = Mesh('Barrel')
    olive, rim, wear, lid = (.195,.218,.118), (.142,.157,.083), (.335,.292,.165), (.238,.247,.14)
    profile = [(0,.35,rim),(.052,.323,olive),(.365,.323,olive),
               (.392,.342,rim),(.413,.323,olive),(.79,.323,olive),(.814,.342,rim),
               (.838,.323,olive),(1.153,.323,olive),(1.2,.35,wear),(1.183,.314,lid)]
    def ring(x,z,y,r,n,color,worn=False):
        return [mesh.vertex((x+r*math.cos(math.tau*i/n),y,z+r*math.sin(math.tau*i/n)),
                            color, .84 if worn and i%5 in (1,2) else 1) for i in range(n)]
    # Keep each pressed crease sharp across the bands and smooth around the circumference.
    for (y0,r0,c0),(y1,r1,c1) in zip(profile,profile[1:]):
        mesh.bridge(ring(0,0,y0,r0,16,c0,c0==wear),ring(0,0,y1,r1,16,c1,c1==wear))
    panel = ring(0,0,1.183,.314,16,lid)
    center = mesh.vertex((0,1.183,0),lid)
    mesh.lid_vertices.update([center,*panel])
    mesh.cap(panel,center,True)
    mesh.cap(ring(0,0,0,.35,16,rim),mesh.vertex((0,0,0),rim),False)
    lower = ring(.155,.075,1.183,.05,6,rim)
    upper = ring(.155,.075,1.199,.045,6,wear)
    mesh.bridge(lower,upper)
    mesh.cap(ring(.155,.075,1.199,.045,6,wear),mesh.vertex((.155,1.199,.075),wear),True)
    return mesh


def detail_atlas():
    rng = random.Random(1536)
    raw = bytearray()
    for y in range(128):
        for x in range(256):
            grain = rng.random()
            if x < 128:
                # Alternate bright and shaded yarn crossings with broad irregular dye.
                warp = (x + int(1.4*math.sin(y*.09))) % 4
                weft = (y + int(1.4*math.sin(x*.08))) % 4
                crossing = (x//4 + y//4) % 2
                fiber = warp if crossing else weft
                val = 197 + (2,11,6,-9)[fiber] + 25*grain + 6*math.sin(x*.3+y*.11)
                rgb = (val,val*.985,val*.956)
            else:
                # Local chips cluster at the foot and beside the two formed hoops.
                near_edge = min(abs(y-h) for h in (6,42,86,120))
                patch = math.sin(x*.26+y*.18)+.65*math.sin(x*.82-y*.55)
                if near_edge < 2.6 and patch+grain > 1.3:
                    rgb = (248,172+30*grain,102)
                else:
                    val = 202+15*grain+8*math.sin(x*.13+y*.17)+8*math.sin(x*.6-y*.04)
                    rgb = (val,val,val*.97)
            raw.extend(max(0,min(255,round(c))) for c in (*rgb,255))
    return base64.b64encode(raw).decode('ascii')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--check', action='store_true')
    args = parser.parse_args()
    data = dict(assetSet=PROFILE, units='metres', origin='feet', detail=detail_atlas(), props=[m.encode() for m in (sandbags(),drum())])
    encoded = json.dumps(data, separators=(',',':'))
    if hashlib.sha256((encoded+'\n').encode()).hexdigest() != 'b5d42156b31f8171bd49c638c336ce3d061de74763665a822d63388aa793ca52':
        raise SystemExit('Published field-props-v2 is immutable; assign the next revision a new recording profile.')
    files = {'clients/unity/Assets/VrCommand/Resources/VrCommand/field-props-v2.json': encoded+'\n',
             'src/VrCommand.Api/wwwroot/console/field-props-v2-data.js': 'export const REFINED_PROPS = '+encoded+';\n'}
    for file, content in files.items():
        path = ROOT/file
        if args.check:
            if path.read_text('utf-8') != content:
                raise SystemExit('Generated asset differs: '+file)
        else:
            path.write_text(content, encoding='utf-8', newline='\n')
    for part in data['props']:
        print(part['kind'], len(part['positions'])//3, 'vertices,', len(part['triangles'])//3, 'triangles')


if __name__ == '__main__':
    main()
