#!/usr/bin/env python3
"""Build a Linux x64 framework-dependent archive from tracked source and a verified bridge."""
import argparse, hashlib, json, os, re, shutil, subprocess, tarfile, tempfile, urllib.request, xml.etree.ElementTree as ET, zipfile
from pathlib import Path
ROOT=Path(__file__).resolve().parent.parent

def run(*args, cwd=ROOT):
    subprocess.run(args,cwd=cwd,check=True)

def main():
    p=argparse.ArgumentParser();p.add_argument('--version',required=True);p.add_argument('--output',type=Path,default=ROOT/'artifacts/releases');p.add_argument('--verify',action='store_true');a=p.parse_args()
    if not re.fullmatch(r'[0-9]+\.[0-9]+\.[0-9]+(?:-[A-Za-z0-9.-]+)?',a.version):p.error('Use a numeric three-part version, optionally with a prerelease suffix')
    identity=subprocess.check_output(['git','rev-parse','HEAD'],cwd=ROOT,text=True).strip()
    # Refuse tracked changes: release identity must actually identify the packaged source.
    if subprocess.check_output(['git','status','--porcelain','--untracked-files=no'],cwd=ROOT):p.error('Commit tracked changes before packaging')
    with tempfile.TemporaryDirectory(prefix='anax-release-') as tmp:
        work=Path(tmp);src=work/'source';src.mkdir()
        with (work/'source.tar').open('wb') as f:subprocess.run(['git','archive',identity],cwd=ROOT,stdout=f,check=True)
        with tarfile.open(work/'source.tar') as t:t.extractall(src,filter='data')
        build=work/'build';pub=work/'Anaximander';
        run('dotnet','publish','Source/Anaximander/Anaximander.csproj','-c','Release','-r','linux-x64','--self-contained','false',f'-p:ArtifactsPath={build}',f'-p:Version={a.version}',f'-p:InformationalVersion={a.version}+{identity}','-o',str(pub),cwd=src)
        shutil.copy2(src/'LICENSE',pub/'LICENSE');shutil.copytree(src/'docs',pub/'docs')
        manifest=json.loads((pub/'halcyon-provenance/manifest.json').read_text())
        if manifest['id']!=os.environ['HalcyonSnapshotId']:raise RuntimeError('Snapshot identity mismatch')
        assets=json.loads((build/'obj/Anaximander/project.assets.json').read_text());notices=pub/'dependency-notices';notices.mkdir()
        packages=[]
        for key,lib in assets['libraries'].items():
            if lib['type']!='package':continue
            base=next(Path(folder)/lib['path'] for folder in assets['packageFolders'] if (Path(folder)/lib['path']).is_dir())
            target=notices/key.replace('/','-');target.mkdir();found=False
            with zipfile.ZipFile(next(base.glob('*.nupkg'))) as z:
                for name in z.namelist():
                    if name.endswith('.nuspec') or re.search(r'(^|/)(license|notice|copying|third.party)',name,re.I):
                        if name.endswith('/'):continue
                        dest=target/name;dest.parent.mkdir(parents=True,exist_ok=True);dest.write_bytes(z.read(name))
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
        provenance={'source_commit':identity,'version':a.version,'rid':'linux-x64','distribution':'framework-dependent','halcyon_snapshot':manifest['id'],'packages':packages,'spdx_license_revision':'31846481de7ea17d92f2f46fad76abe58b2e9bb0'}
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
            subprocess.run(['dotnet','test','Source/UnitTests/IntegrationTests.csproj','-c','Release',f'-p:ArtifactsPath={build}','--filter','TestCategory=Integration'],cwd=src,env=env,check=True)
        print(archive)

if __name__=='__main__':main()
