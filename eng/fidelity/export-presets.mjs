// Writes the 3D page's camera presets as JSON for the Python scripts and the capture guide: node eng/fidelity/export-presets.mjs > eng/fidelity/presets.json
// view3d-presets.test.js fails when the committed file is out of date.
import {exportPresets} from '../map-demo/view3d-presets.js';

process.stdout.write('[\n' + exportPresets().map(entry => ' ' + JSON.stringify(entry)).join(',\n') + '\n]\n');
