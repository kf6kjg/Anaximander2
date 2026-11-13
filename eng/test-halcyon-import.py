#!/usr/bin/env python3
"""Exercise snapshot transport/failure semantics against an actual built snapshot."""
import importlib.machinery
import importlib.util
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest

SCRIPT = Path(__file__).with_name('import-halcyon-libs').resolve()
loader = importlib.machinery.SourceFileLoader('bridge', str(SCRIPT))
spec = importlib.util.spec_from_loader('bridge', loader)
bridge = importlib.util.module_from_spec(spec)
loader.exec_module(bridge)
SNAPSHOT = Path(sys.argv.pop(1)).resolve()
IDENT = json.loads((SNAPSHOT / 'manifest.json').read_text())['id']

class ImportTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix='anax-import-test-')
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.copy = self.root / 'snapshot'
        shutil.copytree(SNAPSHOT, self.copy)

    def command(self, *args, success=True):
        result = subprocess.run([sys.executable, str(SCRIPT), *map(str, args)], capture_output=True, text=True)
        self.assertEqual(result.returncode == 0, success, result.stdout + result.stderr)
        return result

    def test_archive_roundtrip_and_existing_destination(self):
        archive = self.root / 'snapshot.tar.gz'
        self.command('export', '--snapshot', SNAPSHOT, '--expected-id', IDENT, '--archive', archive)
        imported = self.root / 'imported'
        self.command('import', '--archive', archive, '--destination', imported, '--expected-id', IDENT)
        self.assertEqual(bridge.validate(imported, IDENT), bridge.validate(SNAPSHOT, IDENT))
        self.command('import', '--archive', archive, '--destination', imported, '--expected-id', IDENT, success=False)
        bridge.validate(imported, IDENT)

    def test_missing_and_modified_dll(self):
        dll = self.copy / 'net11.0/Chattel.dll'
        dll.unlink()
        with self.assertRaisesRegex(ValueError, 'Invalid Halcyon snapshot'):
            bridge.validate(self.copy, IDENT)
        dll.write_bytes(b'tampered')
        with self.assertRaisesRegex(ValueError, 'modified'):
            bridge.validate(self.copy, IDENT)
        bridge.validate(SNAPSHOT, IDENT)

    def test_stale_tfm_rid_configuration_manifest(self):
        for kw in [dict(expected='0'*64), dict(tfm='net10.0'), dict(configuration='Debug'), dict(rid='win-x64')]:
            with self.subTest(kw=kw), self.assertRaises(ValueError):
                bridge.validate(self.copy, **kw)
        manifest = self.copy / 'manifest.json'
        m = json.loads(manifest.read_text())
        m['sdk'] = 'forged'
        manifest.write_text(json.dumps(m))
        with self.assertRaisesRegex(ValueError, 'identity mismatch'):
            bridge.validate(self.copy, IDENT)

    def test_extra_file_and_package_mismatch(self):
        packages = self.root / 'Directory.Packages.props'
        packages.write_text('<Project />')
        result = self.command('validate', '--snapshot', self.copy, '--expected-id', IDENT,
                             '--consumer-packages', packages, success=False)
        self.assertIn('consumer package mismatch', result.stderr)
        (self.copy / 'net11.0/Unverified.dll').write_bytes(b'extra')
        with self.assertRaisesRegex(ValueError, 'unexpected snapshot files'):
            bridge.validate(self.copy, IDENT)

    def test_unsuccessful_build_preserves_snapshot(self):
        source = self.root / 'source'
        source.mkdir()
        subprocess.run(['git', 'init', '-q', str(source)], check=True)
        (source / 'mise.toml').write_text('[tools]\ndotnet = "11.0.100"\n')
        project = source / bridge.PROJECTS[0]
        project.parent.mkdir(parents=True)
        project.write_text('<broken-project')
        subprocess.run(['git', 'add', '.'], cwd=source, check=True)
        subprocess.run(['git', '-c', 'user.name=Fixture', '-c', 'user.email=fixture@example.invalid',
                        'commit', '-qm', 'synthetic invalid source'], cwd=source, check=True)
        subprocess.run(['mise', 'trust', str(source / 'mise.toml')], check=True, capture_output=True)
        output = self.root / 'failed-snapshot'
        result = self.command('build', '--source', source, '--destination', output, success=False)
        self.assertIn('dotnet build', result.stderr)
        self.assertFalse(output.exists())
        bridge.validate(self.copy, IDENT)
        self.assertEqual(list(self.root.glob('.halcyon-stage-*')), [])

if __name__ == '__main__':
    unittest.main(verbosity=2)
