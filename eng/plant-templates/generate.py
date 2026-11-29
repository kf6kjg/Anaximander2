#!/usr/bin/env python3
# Linden plant template generator (LGPL-2.1-only; see NOTICE in this directory).
"""Regenerate Source/Anaximander/Plants/LindenPlantTable.g.cs from a pinned viewer checkout.

The generator compiles the viewer's own tree and grass code and runs it once per species at rest.
Viewer functions are extracted verbatim from the pinned llvotree.cpp/.h and llvograss.cpp/.h into a
disposable build directory, together with unmodified llmath, llxml and llcommon sources, and linked
with the small harness in harness/. Nothing is written to the viewer checkout. The committed table
contains numbers and UUIDs only.

    python3 eng/plant-templates/generate.py --viewer ../viewers/phoenix-firestorm
    python3 eng/plant-templates/generate.py --viewer ../viewers/phoenix-firestorm --check

--check regenerates in memory and fails unless the result is byte-identical to the table.

Reproducibility is conditional. A regeneration is byte-identical only with the same g++ version banner (it is
written into the table), on x86-64 Linux (the viewer's -msse2 -m64 flags), with the same libm (glibc version,
also written into the table: the viewer code calls cos, sin, sqrt, atan2 and their float forms), and with the
viewer's local autobuild packages (build-linux-x86_64/packages: boost, glm, expat). Only the package version
strings are recorded, not their hashes. A different banner or libc therefore fails --check even when every
number is the same; compare the numeric lines of the two tables before concluding that the data changed.
The generator also fails on any viewer warning, such as an "Incomplete definition" from a species that does
not parse, and refuses a build directory inside this repository.
"""
import argparse, hashlib, platform, re, subprocess, sys, tempfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent.parent
OUTPUT = ROOT / 'Source/Anaximander/Plants/LindenPlantTable.g.cs'
VIEWER_REPOSITORY = 'https://github.com/FirestormViewer/phoenix-firestorm'
VIEWER_REVISION = 'e5a7184ae263644d4d65d0c6d0a9ab227f9696b8'
LIBC = ' '.join(platform.libc_ver())
if not re.fullmatch(r'[A-Za-z0-9 ._-]*', LIBC):
    sys.exit('unexpected libc identification')
COMMAND = 'python3 eng/plant-templates/generate.py --viewer <phoenix-firestorm checkout at the pinned revision>'

# Viewer files read or compiled. Each must match its blob at the pinned revision.
EXTRACTED = ['indra/newview/llvotree.cpp', 'indra/newview/llvotree.h',
             'indra/newview/llvograss.cpp', 'indra/newview/llvograss.h',
             'indra/newview/app_settings/trees.xml', 'indra/newview/app_settings/grass.xml']
COMPILED = ['indra/llmath/m3math.cpp', 'indra/llmath/m4math.cpp', 'indra/llmath/llquaternion.cpp',
            'indra/llmath/v2math.cpp', 'indra/llmath/v3math.cpp', 'indra/llmath/v3dmath.cpp',
            'indra/llmath/v4math.cpp', 'indra/llmath/v3color.cpp', 'indra/llmath/v4color.cpp',
            'indra/llmath/v4coloru.cpp', 'indra/llxml/llxmltree.cpp', 'indra/llxml/llxmlparser.cpp',
            'indra/llcommon/llstringtable.cpp', 'indra/llcommon/lluuid.cpp', 'indra/llcommon/llformat.cpp']
HEADER_DIRS = ['indra/llcommon', 'indra/llmath', 'indra/llxml']
HARNESS = ['harness/harness_stubs.h', 'harness/harness_stubs.cpp', 'harness/tree_unit.cpp',
           'harness/grass_unit.cpp', 'harness/main.cpp']
GENERATOR_FILES = ['generate.py'] + HARNESS  # the code; notices may change without regenerating
# The pinned viewer's own Release compile flags (build.ninja), less PCH, -g and -Werror.
CXXFLAGS = ['-std=gnu++20', '-O3', '-pipe', '-fexceptions', '-fno-math-errno', '-fno-strict-aliasing', '-fsigned-char',
            '-msse2', '-m64', '-pthread', '-w', '-ffunction-sections', '-fdata-sections',
            '-DLL_RELEASE=1', '-DLL_RELEASE_FOR_DOWNLOAD=1', '-DNDEBUG', '-DLL_LINUX=1', '-DADDRESS_SIZE=64',
            '-DBOOST_BIND_GLOBAL_PLACEHOLDERS', '-DGLM_ENABLE_EXPERIMENTAL=1', '-DGLM_FORCE_DEFAULT_ALIGNED_GENTYPES=1',
            '-DOPENSIM']
PACKAGES = ['boost', 'glm', 'expat']


def git(viewer, *args):
    return subprocess.check_output(['git', '-C', str(viewer), *args], text=True).strip()


def verify_viewer(viewer):
    head = git(viewer, 'rev-parse', 'HEAD')
    if head != VIEWER_REVISION:
        sys.exit(f'viewer HEAD is {head}, expected {VIEWER_REVISION}')
    blobs = {}
    for path in EXTRACTED + COMPILED:
        expected = git(viewer, 'rev-parse', f'{VIEWER_REVISION}:{path}')
        actual = git(viewer, 'hash-object', path)
        if actual != expected:
            sys.exit(f'{path} differs from the pinned revision ({actual} != {expected})')
        blobs[path] = expected
    # Headers are included from these directories, so no file there may differ, be untracked or be ignored.
    dirty = git(viewer, 'status', '--porcelain', '--untracked-files=all', '--ignored', '--', *HEADER_DIRS, *EXTRACTED)
    if dirty:
        sys.exit('viewer sources differ from the pinned revision:\n' + dirty)
    return blobs


def skip_literal(text, i):
    """Return the index after a comment or string/char literal starting at i, or i if none starts there."""
    if text.startswith('//', i):
        j = text.find('\n', i)
        return len(text) if j < 0 else j
    if text.startswith('/*', i):
        return text.index('*/', i) + 2
    if text[i] in '"\'':
        quote, j = text[i], i + 1
        while text[j] != quote:
            j += 2 if text[j] == '\\' else 1
        return j + 1
    return i


def block_end(text, start):
    """Index just past the brace block that opens at the first '{' at or after start."""
    i = text.index('{', start)
    depth = 0
    while True:
        j = skip_literal(text, i)
        if j != i:
            i = j
            continue
        if text[i] == '{':
            depth += 1
        elif text[i] == '}':
            depth -= 1
            if depth == 0:
                return i + 1
        i += 1


def unique(text, needle, what):
    if text.count(needle) != 1:
        sys.exit(f'{what}: expected exactly one "{needle}"')
    return text.index(needle)


def function(text, signature):
    start = unique(text, signature, 'function')
    line = text.rindex('\n', 0, start) + 1
    if line != start and text[line:start].strip() not in ('', 'bool', 'void'):
        sys.exit(f'unexpected text before {signature}')
    return text[line:block_end(text, start)] + '\n'


def file_scope(text, pattern):
    return [m.group(0) for m in re.finditer(pattern, text, re.M)]


MEMBER = re.compile(r'^[ \t]*(?:static\s+)?(?:const\s+)?(?:U8|U16|U32|S32|F32|LLVector3|LLQuaternion|SpeciesMap|LLPointer<\w+>)'
                    r'\s+\w+\s*(?:\[\d+\])?\s*;', re.M)


def class_pieces(header, class_line, struct_name, methods):
    start = unique(header, class_line, 'class')
    body = header[header.index('{', start) + 1:block_end(header, start) - 1]
    s = unique(body, f'struct {struct_name}', 'struct')
    struct = body[s:block_end(body, s)] + ';'
    rest = body[:s] + body[block_end(body, s):]
    typedef = re.search(rf'typedef std::map<U32, {struct_name}\*> SpeciesMap;', rest).group(0)
    members = [m.group(0).strip() for m in MEMBER.finditer(rest)]
    declarations = []
    for name in methods:
        found = re.findall(rf'^[ \t]*(?:/\*virtual\*/\s*)?(?:static\s+)?(?:void|bool)\s+{name}\s*\([^;]*\);', rest, re.M)
        if len(found) != 1:
            sys.exit(f'method declaration {name}: found {len(found)}')
        declarations.append(found[0].strip())
    return struct, typedef, members, declarations


def write_tree_sources(viewer, build):
    header = (viewer / 'indra/newview/llvotree.h').read_text()
    source = (viewer / 'indra/newview/llvotree.cpp').read_text()
    methods = ['initClass', 'updateGeometry', 'updateMesh', 'calcNumVerts', 'appendMesh', 'genBranchPipeline']
    struct, typedef, members, declarations = class_pieces(header, 'class LLVOTree : public LLViewerObject', 'TreeSpeciesData', methods)
    append = next(d for d in declarations if ' appendMesh(' in d)
    lines = ['// Generated by eng/plant-templates/generate.py from llvotree.h (LGPL-2.1-only). Do not edit.',
             'class LLVOTree : public LLViewerObject', '{', 'public:', struct, typedef, *members, *declarations,
             append.replace(' appendMesh(', ' appendMeshViewer('),
             'LLVOTree();', 'void harnessLoadSpecies();',
             'struct HarnessRecord { LLMatrix4 mMatrix; S32 mVertStart; S32 mVertCount; };',
             'std::vector<HarnessRecord> mHarnessRecords;', '};', '']
    (build / 'llvotree_class.inc').write_text('\n'.join(lines))

    constants = file_scope(source, r'^(?:const\s+)?(?:S32|F32|LLVOTree::SpeciesMap)\s+(?:LLVOTree::)?\w+(?:\[[^\]\n]*\])?\s*(?:=[^;\n]*)?;')
    update = function(source, 'U32 LLVOTree::processUpdateMessage(')
    load = update[unique(update, '    if (mData)\n', 'species load'):unique(update, '    // position change not caused by us', 'species load')]
    parts = ['// Generated by eng/plant-templates/generate.py from llvotree.cpp (LGPL-2.1-only). Do not edit.', *constants, '',
             function(source, 'void LLVOTree::initClass()'),
             'void LLVOTree::harnessLoadSpecies()\n{\n' + load + '}\n',
             function(source, 'bool LLVOTree::updateGeometry(LLDrawable *drawable)'),
             function(source, 'void LLVOTree::updateMesh()'),
             function(source, 'void LLVOTree::appendMesh(').replace('LLVOTree::appendMesh(', 'LLVOTree::appendMeshViewer('),
             function(source, 'void LLVOTree::genBranchPipeline('),
             function(source, 'void LLVOTree::calcNumVerts(')]
    (build / 'llvotree_extract.inc').write_text('\n'.join(parts))


def write_grass_sources(viewer, build):
    header = (viewer / 'indra/newview/llvograss.h').read_text()
    source = (viewer / 'indra/newview/llvograss.cpp').read_text()
    struct, typedef, members, declarations = class_pieces(header, 'class LLVOGrass : public LLAlphaObject', 'GrassSpeciesData', ['initClass'])
    members = [m for m in members if m.startswith('static')]
    lines = ['// Generated by eng/plant-templates/generate.py from llvograss.h (LGPL-2.1-only). Do not edit.',
             'class LLVOGrass : public LLAlphaObject', '{', 'public:', struct, typedef, *members, *declarations, '};', '']
    (build / 'llvograss_class.inc').write_text('\n'.join(lines))
    constants = file_scope(source, r'^(?:const\s+)?(?:S32|F32|LLVOGrass::SpeciesMap)\s+(?:LLVOGrass::)?\w+\s*(?:\[[^\]\n]*\])?\s*(?:=[^;\n]*)?;')
    parts = ['// Generated by eng/plant-templates/generate.py from llvograss.cpp (LGPL-2.1-only). Do not edit.', *constants, '',
             function(source, 'void LLVOGrass::initClass()')]
    (build / 'llvograss_extract.inc').write_text('\n'.join(parts))


def llsd(node):
    """Decode the LLSD XML maps and strings autobuild writes to installed-packages.xml."""
    if node.tag == 'map':
        children = list(node)
        return {k.text: llsd(v) for k, v in zip(children[::2], children[1::2])}
    return node.text or ''


def package_versions(packages):
    """Versions of the header-only autobuild packages (and expat) the pinned viewer installed."""
    import xml.etree.ElementTree as ET
    installed = llsd(ET.parse(packages.parent / 'installed-packages.xml').getroot()[0])['dependencies']
    found = []
    for name in PACKAGES:
        description = installed[name]['package_description']
        found.append(f'{name} {description["version"]} {description.get("vcs_revision", "?")}')
    return found


def build_and_run(viewer, packages, build):
    write_tree_sources(viewer, build)
    write_grass_sources(viewer, build)
    includes = [f'-I{build}', f'-I{HERE / "harness"}'] + [f'-I{viewer / d}' for d in HEADER_DIRS] + [f'-I{packages}', f'-I{packages / "expat"}', f'-I{packages / "apr-1"}']
    objects = []
    sources = [viewer / p for p in COMPILED] + [HERE / p for p in HARNESS if p.endswith('.cpp')]
    for i, src in enumerate(sources):
        obj = build / f'{i:02d}-{src.stem}.o'
        subprocess.run(['g++', *CXXFLAGS, *includes, '-c', str(src), '-o', str(obj)], check=True)
        objects.append(str(obj))
    expat = packages.parent / 'lib/release/libexpat.a'
    exe = build / 'plant-harness'
    # Sections no recorded code path reaches (UUID generation, LLSD serialization) are discarded,
    # so only the services the extracted code actually calls need harness stand-ins.
    subprocess.run(['g++', '-pthread', '-Wl,--gc-sections', *objects, str(expat), '-o', str(exe)], check=True)
    run = subprocess.run([str(exe), str(viewer / 'indra/newview/app_settings')], text=True, stdout=subprocess.PIPE, stderr=subprocess.PIPE, check=True)
    # The viewer logs a warning (and carries on with stale values) when a species attribute does not parse.
    if run.stderr.strip():
        sys.exit('the viewer code reported problems; the table would not be trustworthy:\n' + run.stderr)
    return run.stdout


def generator_hash():
    digest = hashlib.sha256()
    for name in sorted(GENERATOR_FILES):
        digest.update(name.encode() + b'\0' + hashlib.sha256((HERE / name).read_bytes()).hexdigest().encode() + b'\n')
    return digest.hexdigest()


def literal(value):
    """C# float literal for a harness value printed with %.9g (round-trips binary32)."""
    if not re.fullmatch(r'-?(?:\d+(?:\.\d*)?|\.\d+)(?:e[-+]?\d+)?', value):
        sys.exit(f'non-finite or malformed number {value!r}')
    return value + 'f'


def csharp_string(value):
    if not re.fullmatch(r'[A-Za-z0-9 ._()-]*', value):
        sys.exit(f'unexpected characters in name {value!r}')
    return '"' + value + '"'


def render(raw, blobs, versions, compiler):
    species, rings, segments, leaves, counts, fallback, grass = {}, {}, {}, {}, {}, {}, []
    base_offset, grass_constants = None, None
    for line in raw.splitlines():
        head, _, rest = line.partition(' ')
        f = rest.split(' ')
        if head == 'species':
            name = rest.split(' name=', 1)[1]
            species[int(f[0])] = (f[1], f[2:20], name)
        elif head == 'ring':
            rings.setdefault(int(f[0]), []).append(f[2:5])
        elif head == 'segment':
            segments.setdefault(int(f[0]), []).append(f[2:])
        elif head == 'leaf':
            leaves.setdefault(int(f[0]), []).append(f[2:])
        elif head == 'counts':
            counts[int(f[0])] = (int(f[1]), int(f[2]))
        elif head == 'fallback':
            fallback[int(f[0])] = int(f[1])
        elif head == 'base_offset':
            base_offset = f
        elif head == 'grass':
            grass.append((int(f[0]), f[1], f[2], f[3], rest.split(' name=', 1)[1]))
        elif head == 'grass_constants':
            grass_constants = f
        elif head not in ('tree_count', 'grass_count'):
            sys.exit(f'unexpected harness record {head}')
    # Trees: the harness ran the viewer's unknown-species fallback. Grass: the viewer picks the first entry of its sorted map, so the lowest id is derived below.
    if set(fallback.values()) != {min(species)}:
        sys.exit(f'unexpected unknown-species fallback {fallback}')
    for s in species:
        if counts[s] != (len(segments.get(s, [])), len(leaves.get(s, []))):
            sys.exit(f'species {s}: count mismatch')

    out = ['// <auto-generated>',
           '// Linden tree and grass species table: numbers and UUIDs produced by running the viewer\'s own',
           '// trees.xml/grass.xml parsing and LLVOTree::genBranchPipeline once per species at rest. It contains',
           '// no viewer code. Regenerate (and verify byte for byte with --check) with:',
           f'//   {COMMAND}',
           '// Do not edit by hand. Byte-for-byte regeneration needs the same compiler banner, libc and x86-64 Linux',
           '// (recorded below) and the viewer\'s local autobuild packages; see eng/plant-templates/NOTICE.',
           '// </auto-generated>',
           'namespace Anaximander.Plants;',
           '',
           'internal static partial class LindenPlantTable {',
           f'    internal const string ViewerRepository = "{VIEWER_REPOSITORY}";',
           f'    internal const string ViewerRevision = "{VIEWER_REVISION}";',
           f'    internal const string GeneratorSha256 = "{generator_hash()}";',
           f'    internal const string Command = "{COMMAND}";',
           f'    internal const string Compiler = "{compiler}";',
           f'    internal const string Libc = "{LIBC}";',
           f'    internal const string Architecture = "{platform.machine()}";',
           '    internal static readonly string[] ViewerSources = {']
    out += [f'        "{path} {blob}",' for path, blob in sorted(blobs.items())]
    out += ['    };', '    internal static readonly string[] HeaderPackages = {']
    out += [f'        "{v}",' for v in versions]
    out += ['    };',
            '',
            '    /// <summary>Viewer base offset in metres, applied after scaling: the tree base sits this far below the prim position.</summary>',
            f'    internal const float BaseOffsetZ = {literal(base_offset[2])};',
            f'    internal const int UnknownTreeSpeciesFallback = {min(species)};',
            '',
            '    internal static readonly TreeSpeciesRecord[] Trees = {']
    for s in sorted(species):
        uuid, p, name = species[s]
        params = ', '.join(literal(v) if i not in (4, 6) else v for i, v in enumerate(p))
        out.append(f'        new({s}, {csharp_string(name)}, "{uuid}", {params},')
        out.append('            rings: new float[] { ' + ', '.join(literal(v) for r in rings[s] for v in r) + ' },')
        out.append('            segments: new float[] {')
        out += ['                ' + ', '.join(literal(v) for v in r) + ',' for r in segments.get(s, [])]
        out.append('            },')
        out.append('            leaves: new float[] {')
        out += ['                ' + ', '.join(literal(v) for v in r) + ',' for r in leaves.get(s, [])]
        out.append('            }),')
    out += ['    };', '',
            f'    internal const int GrassMaxBlades = {grass_constants[0]};',
            f'    internal const float GrassBladeBase = {literal(grass_constants[1])};',
            f'    internal const float GrassBladeHeight = {literal(grass_constants[2])};',
            f'    internal const float GrassDistributionSd = {literal(grass_constants[3])};',
            f'    internal const int UnknownGrassSpeciesFallback = {min(g[0] for g in grass)};',
            '',
            '    internal static readonly GrassSpeciesRecord[] Grasses = {']
    out += [f'        new({g[0]}, {csharp_string(g[4])}, "{g[1]}", {literal(g[2])}, {literal(g[3])}),' for g in sorted(grass)]
    out += ['    };', '}', '']
    return '\n'.join(out)


def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument('--viewer', type=Path, required=True, help='phoenix-firestorm checkout at the pinned revision (read only)')
    p.add_argument('--packages', type=Path, help='its autobuild packages/include (default: VIEWER/build-linux-x86_64/packages/include)')
    p.add_argument('--build-dir', type=Path, help='disposable build directory (default: a temporary directory)')
    p.add_argument('--output', type=Path, default=OUTPUT)
    p.add_argument('--check', action='store_true', help='fail unless regeneration is byte-identical to --output (needs the same g++ banner, libc, x86-64 Linux and autobuild packages as the committed table)')
    a = p.parse_args()
    viewer = a.viewer.resolve()
    packages = (a.packages or viewer / 'build-linux-x86_64/packages/include').resolve()
    blobs = verify_viewer(viewer)
    if platform.machine() != 'x86_64' or platform.system() != 'Linux':
        sys.exit('the generator runs on x86-64 Linux only (the viewer flags are -msse2 -m64)')
    compiler = subprocess.check_output(['g++', '--version'], text=True).splitlines()[0]
    if not re.fullmatch(r'[A-Za-z0-9 ._()+-]*', compiler):
        sys.exit('unexpected compiler banner')
    with tempfile.TemporaryDirectory(prefix='plant-templates-') as tmp:
        build = (a.build_dir or Path(tmp)).resolve()
        if build.is_relative_to(viewer):
            sys.exit('the build directory must be outside the viewer checkout')
        if build.is_relative_to(ROOT):
            sys.exit('the build directory must be outside this repository: it receives extracted LGPL viewer code')
        build.mkdir(parents=True, exist_ok=True)
        raw = build_and_run(viewer, packages, build)
        (build / 'harness-output.txt').write_text(raw)
    table = render(raw, blobs, package_versions(packages), compiler).encode()
    if a.check:
        current = a.output.read_bytes() if a.output.exists() else b''
        if current != table:
            sys.exit(f'{a.output} differs from the regenerated table')
        print(f'{a.output}: identical ({hashlib.sha256(table).hexdigest()})')
        return
    a.output.parent.mkdir(parents=True, exist_ok=True)
    a.output.write_bytes(table)
    print(f'{a.output}: {hashlib.sha256(table).hexdigest()}')


if __name__ == '__main__':
    main()
