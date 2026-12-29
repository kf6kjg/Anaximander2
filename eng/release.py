#!/usr/bin/env python3
"""Build a Linux x64 framework-dependent archive from tracked source, restoring in locked mode (ADR 0062)."""
import argparse, hashlib, json, os, re, shutil, subprocess, tarfile, tempfile, urllib.request, xml.etree.ElementTree as ET, zipfile
from pathlib import Path
ROOT=Path(__file__).resolve().parent.parent

def run(*args, cwd=ROOT):
    subprocess.run(args,cwd=cwd,check=True)

def collect_notices(assets_path,notices):
    """Copies each resolved package's nuspec and license/notice files (or the SPDX text of its license expression) into notices."""
    assets=json.loads(Path(assets_path).read_text());notices.mkdir()
    packages=[]
    for key,lib in assets['libraries'].items():
        if lib['type']!='package':continue
        base=next(Path(folder)/lib['path'] for folder in assets['packageFolders'] if (Path(folder)/lib['path']).is_dir())
        target=notices/key.replace('/','-');target.mkdir();found=False
        with zipfile.ZipFile(next(base.glob('*.nupkg'))) as z:
            for name in z.namelist():
                if name.endswith('.nuspec') or re.search(r'(^|/)(license|notice|copying|third.party)',name,re.I):
                    if name.endswith('/'):continue
                    # Package entry names are untrusted paths: refuse absolute names and any that leave the notice folder.
                    rel=Path(name.replace('\\','/'))
                    if rel.is_absolute() or '..' in rel.parts or ':' in name:raise RuntimeError('Unsafe entry name in '+key)
                    dest=target/rel;dest.parent.mkdir(parents=True,exist_ok=True);dest.write_bytes(z.read(name))
                    if not name.endswith('.nuspec'):found=True
        nuspec=ET.parse(next(base.glob('*.nuspec')));expression=next((n.text for n in nuspec.iter() if n.tag.endswith('}license') and n.attrib.get('type')=='expression'),None)
        if expression:
            for license_id in re.findall(r'[A-Za-z0-9.+-]+',expression):
                if license_id in ('AND','OR','WITH'):continue
                url=f'https://raw.githubusercontent.com/spdx/license-list-data/31846481de7ea17d92f2f46fad76abe58b2e9bb0/text/{license_id}.txt'
                (target/(license_id+'.txt')).write_bytes(urllib.request.urlopen(url,timeout=30).read());found=True
        if not found:
            url=next((n.text for n in nuspec.iter() if n.tag.endswith('}licenseUrl')),None)
            if not url:raise RuntimeError('No license for '+key)
            (target/'upstream-license').write_bytes(urllib.request.urlopen(url,timeout=30).read())
        packages.append(key)
    return packages

def publish_relay(src,build,out,version,identity):
    """Publishes Source/LiveMap.Relay into out with its dependency notices and provenance."""
    run('dotnet','publish','Source/LiveMap.Relay/LiveMap.Relay.csproj','-c','Release','-r','linux-x64','--self-contained','false','-p:RestoreLockedMode=true',f'-p:ArtifactsPath={build}',f'-p:Version={version}',f'-p:InformationalVersion={version}+{identity}','-o',str(out),cwd=src)
    packages=collect_notices(Path(build)/'obj/LiveMap.Relay/project.assets.json',out/'dependency-notices')
    provenance={'source_commit':identity,'version':version,'rid':'linux-x64','distribution':'framework-dependent','executable':'LiveMap.Relay','packages':packages,'spdx_license_revision':'31846481de7ea17d92f2f46fad76abe58b2e9bb0'}
    (out/'release-provenance.json').write_text(json.dumps(provenance,indent=2)+'\n')

# SemVer 2.0.0 without build metadata: three numbers without leading zeros, then an optional dot-separated prerelease (3.0.0-rc.1).
VERSION_PATTERN=r'(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?'

def version_from_tag(tag):
    """The version a release tag names: v3.0.0 is 3.0.0 and v3.0.0-rc.1 is 3.0.0-rc.1 (ADR 0084). Anything else is refused."""
    if not tag.startswith('v') or not re.fullmatch(VERSION_PATTERN,tag[1:]):raise ValueError(f'{tag!r} is not a release tag: use vMAJOR.MINOR.PATCH or vMAJOR.MINOR.PATCH-PRERELEASE')
    return tag[1:]

def require_tag_names(tag,identity,cwd=ROOT):
    """Refuses a tag that already exists and names another commit than identity, so an archive made with --tag is the tag's source."""
    tagged=subprocess.run(['git','rev-parse','--verify','--quiet',tag+'^{commit}'],cwd=cwd,capture_output=True,text=True).stdout.strip()
    if tagged and tagged!=identity:raise ValueError(f'{tag} names {tagged}, not HEAD {identity}')

def check_textures(notices,pub):
    """The publish must carry the texture encoder and transcoder exactly as recorded, with their licences, and the library that runs them."""
    for entry in json.loads((notices/'vendored-files.json').read_text())['files']:
        path=pub/'basis'/entry['file']
        if not path.is_file() or hashlib.sha256(path.read_bytes()).hexdigest()!=entry['sha256']:raise RuntimeError('The publish lacks the recorded '+entry['file'])
    for name in ('LICENSE','NOTICE','NOTICE.md','Zstandard-LICENSE'):
        if not (pub/'third-party-notices/BasisUniversal'/name).is_file():raise RuntimeError('The publish lacks the basis_universal notice '+name)
    if not (pub/'libwasmtime.so').is_file():raise RuntimeError('The publish lacks libwasmtime.so')

def main():
    p=argparse.ArgumentParser();which=p.add_mutually_exclusive_group(required=True)
    which.add_argument('--version',help='the version to package, MAJOR.MINOR.PATCH[-PRERELEASE]')
    which.add_argument('--tag',help='a release tag, vMAJOR.MINOR.PATCH[-PRERELEASE]; when it exists it must name HEAD')
    p.add_argument('--print-version',action='store_true',help='print the version and stop, packaging nothing')
    p.add_argument('--output',type=Path,default=ROOT/'artifacts/releases');p.add_argument('--verify',action='store_true');a=p.parse_args()
    if a.tag is not None:
        try:a.version=version_from_tag(a.tag)
        except ValueError as e:p.error(str(e))
    elif not re.fullmatch(VERSION_PATTERN,a.version):p.error('Use a three-part version without leading zeros, optionally with a prerelease suffix')
    if a.print_version:print(a.version);return
    identity=subprocess.check_output(['git','rev-parse','HEAD'],cwd=ROOT,text=True).strip()
    if a.tag is not None:
        try:require_tag_names(a.tag,identity)
        except ValueError as e:p.error(str(e))
    # Refuse tracked changes: release identity must actually identify the packaged source.
    if subprocess.check_output(['git','status','--porcelain','--untracked-files=no'],cwd=ROOT):p.error('Commit tracked changes before packaging')
    with tempfile.TemporaryDirectory(prefix='anax-release-') as tmp:
        work=Path(tmp);src=work/'source';src.mkdir()
        with (work/'source.tar').open('wb') as f:subprocess.run(['git','archive',identity],cwd=ROOT,stdout=f,check=True)
        with tarfile.open(work/'source.tar') as t:t.extractall(src,filter='data')
        build=work/'build';pub=work/'Anaximander';
        # The texture modules (ADR 0096) are pinned by the archived source and fetched, or taken from this checkout; either way against its recorded SHA-256.
        modules=ROOT/'third-party/BasisUniversal/modules'
        run('python3','eng/vendor-basis.py',*(['--from',str(modules)] if modules.is_dir() else []),cwd=src)
        run('dotnet','publish','Source/Anaximander/Anaximander.csproj','-c','Release','-r','linux-x64','--self-contained','false','-p:RestoreLockedMode=true',f'-p:ArtifactsPath={build}',f'-p:Version={a.version}',f'-p:InformationalVersion={a.version}+{identity}','-o',str(pub),cwd=src)
        shutil.copy2(src/'LICENSE',pub/'LICENSE');shutil.copy2(src/'README.md',pub/'README.md');shutil.copytree(src/'docs',pub/'docs')  # the docs link to the README
        packages=collect_notices(build/'obj/Anaximander/project.assets.json',pub/'dependency-notices')
        # The Halcyon packages carry no licence files; their notices (BSD-3-Clause StratusAsset, Apache-2.0 WHIP client, MIT Chattel and LibLog) are
        # tracked in third-party/Halcyon (ADR 0062) and must be in the archive, beside the other notices and in the publish's third-party-notices.
        expected=sorted(f.name for f in (src/'third-party/Halcyon').iterdir())
        if 'StratusAsset-BSD-3-Clause-header.txt' not in expected or 'Halcyon.Whip.Client-LICENSE' not in expected:raise RuntimeError('third-party/Halcyon is incomplete')
        shutil.copytree(src/'third-party/Halcyon',pub/'dependency-notices/Halcyon')
        if sorted(f.name for f in (pub/'third-party-notices/Halcyon').iterdir())!=expected:raise RuntimeError('The publish lacks the Halcyon notices')
        check_textures(src/'third-party/BasisUniversal',pub)
        shutil.copytree(src/'third-party/BasisUniversal',pub/'dependency-notices/BasisUniversal',ignore=shutil.ignore_patterns('modules'))
        # Animated objects are posed on the viewers' skeleton, a content file of the LibreMetaverse package (ADR 0092). The container image is built from this archive.
        if not (pub/'linden/character/avatar_skeleton.xml').is_file():raise RuntimeError('The publish lacks the avatar skeleton')
        # The live map relay (ADR 0045) ships beside the application as its own framework-dependent executable, with its own notices
        # and provenance; nothing in the application's own files changes.
        publish_relay(src,build,pub/'live-map-relay',a.version,identity)
        provenance={'source_commit':identity,'version':a.version,'rid':'linux-x64','distribution':'framework-dependent','package_locks':{str(f.relative_to(src)):hashlib.sha256(f.read_bytes()).hexdigest() for f in sorted(src.rglob('packages.lock.json'))},'packages':packages,'spdx_license_revision':'31846481de7ea17d92f2f46fad76abe58b2e9bb0'}
        (pub/'release-provenance.json').write_text(json.dumps(provenance,indent=2)+'\n')
        hashes={str(f.relative_to(pub)):hashlib.sha256(f.read_bytes()).hexdigest() for f in sorted(pub.rglob('*')) if f.is_file()}
        (pub/'SHA256SUMS.json').write_text(json.dumps(hashes,indent=2)+'\n')
        a.output.mkdir(parents=True,exist_ok=True);archive=a.output.resolve()/f'Anaximander-{a.version}-linux-x64.tar.gz'
        with tarfile.open(archive,'w:gz') as t:t.add(pub,arcname='Anaximander')
        archive.with_suffix(archive.suffix+'.sha256').write_text(hashlib.sha256(archive.read_bytes()).hexdigest()+'  '+archive.name+'\n')
        if a.verify:
            extracted=work/'extracted';extracted.mkdir()
            with tarfile.open(archive) as t:t.extractall(extracted,filter='data')
            env=dict(os.environ,ANAX_PROCESS_APP_DLL=str(extracted/'Anaximander/Anaximander.dll'),ANAX_TEST_CONTAINER_USER=f'{os.getuid()}:{os.getgid()}')
            subprocess.run(['dotnet','test','Source/UnitTests/IntegrationTests.csproj','-c','Release','-p:RestoreLockedMode=true',f'-p:ArtifactsPath={build}','--filter','TestCategory=Integration'],cwd=src,env=env,check=True)
            # The extracted relay executable, as an operator runs it, against the stand-in producer.
            relay_env=dict(os.environ,LIVEMAP_RELAY_DLL=str(extracted/'Anaximander/live-map-relay/LiveMap.Relay.dll'))
            subprocess.run(['dotnet','test','Source/LiveMap.Relay.Tests/LiveMap.Relay.Tests.csproj','-c','Release','-p:RestoreLockedMode=true',f'-p:ArtifactsPath={build}','--filter','TestCategory=RelayProcess'],cwd=src,env=relay_env,check=True)
        print(archive)

if __name__=='__main__':main()
