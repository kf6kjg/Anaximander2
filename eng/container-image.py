#!/usr/bin/env python3
"""Build the standard OCI image from a checksummed release archive; never pushes."""
import argparse,hashlib,json,shutil,subprocess,tarfile,tempfile
from pathlib import Path
p=argparse.ArgumentParser();p.add_argument('--archive',type=Path,required=True);p.add_argument('--sha256',required=True);p.add_argument('--tag',required=True);a=p.parse_args()
if hashlib.sha256(a.archive.read_bytes()).hexdigest()!=a.sha256: p.error('Archive checksum mismatch')
with tempfile.TemporaryDirectory(prefix='anax-image-') as tmp:
    context=Path(tmp)
    with tarfile.open(a.archive) as t:t.extractall(context,filter='data')
    app=context/'Anaximander';meta=json.loads((app/'release-provenance.json').read_text())
    for name,digest in json.loads((app/'SHA256SUMS.json').read_text()).items():
        target=(app/name).resolve()
        if not target.is_relative_to(app.resolve()) or hashlib.sha256(target.read_bytes()).hexdigest()!=digest:raise ValueError('Invalid archive file: '+name)
    if meta['rid']!='linux-x64':raise ValueError('Only Linux x64 is supported')
    root=Path(__file__).resolve().parent.parent
    for name in ('Dockerfile','container-log4net.config'):shutil.copy2(root/'deploy/container'/name,context/name)
    subprocess.run(['docker','build','--platform','linux/amd64','--build-arg','VERSION='+meta['version'],'--build-arg','REVISION='+meta['source_commit'],'--tag',a.tag,str(context)],check=True)
