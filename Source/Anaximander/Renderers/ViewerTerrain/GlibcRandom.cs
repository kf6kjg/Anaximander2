// GlibcRandom.cs
//
// The sequence of glibc's rand() after srand(seed), for the viewer's terrain noise tables (ADR 0065, owner decision: the reference viewer
// is Firestorm on Linux). Written from glibc's documented additive feedback generator (random_r, TYPE_3: degree 31, separation 3): 34 seed
// words from the Park-Miller step, then r[i] = r[i-31] + r[i-3] modulo 2^32, the first 310 outputs discarded, and each output the word
// shifted right by one.

using System.Collections.Generic;

namespace Anaximander.ViewerTerrain {
	internal sealed class GlibcRandom {
		private const int Degree = 31, Separation = 3, Discarded = 310;
		private readonly List<uint> _words = new(Discarded + 64);
		private int _next;

		internal GlibcRandom(uint seed) {
			if (seed == 0) seed = 1; // glibc: srandom(0) seeds 1.
			_words.Add(seed);
			for (int i = 1; i < Degree; ++i) _words.Add((uint)(16807L * _words[i - 1] % 2147483647L));
			for (int i = Degree; i < Degree + Separation; ++i) _words.Add(_words[i - Degree]);
			_next = Degree + Separation + Discarded;
		}

		/// <summary>The next value of rand(), 0 to 2^31 - 1.</summary>
		internal int Next() {
			while (_words.Count <= _next) {
				int i = _words.Count;
				_words.Add(unchecked(_words[i - Degree] + _words[i - Separation]));
			}
			return (int)(_words[_next++] >> 1);
		}
	}
}
