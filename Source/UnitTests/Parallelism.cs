using NUnit.Framework;

// Fixtures run in parallel; the tests inside one fixture stay sequential, so [SetUp] state and instance fields need no thought.
// A fixture that touches process-wide state must be [NonParallelizable] (it then runs alone, after the parallel fixtures finish):
// the log4net repository (capturing or reconfiguring log output), process-wide memory or GC measurements, shared static caches whose
// contents are asserted, console redirection, the current directory, culture or environment variables, fixed ports or paths, and
// processes launched from the tests. Temporary files go in Directory.CreateTempSubdirectory, listeners bind to port 0. See docs/building.md.
[assembly: Parallelizable(ParallelScope.Fixtures)]
// Six workers: rendering tests are memory-bandwidth bound; measured, 4 workers finished the suite 12 percent later and 12 workers 18 percent later.
[assembly: LevelOfParallelism(6)]
