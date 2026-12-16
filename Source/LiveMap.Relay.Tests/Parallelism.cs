using NUnit.Framework;

// Fixtures run in parallel (tests inside one fixture stay sequential). Every relay host listens on port 0 and many tests are timing based,
// so the level is moderate. A fixture that touches process-wide state or launches the relay executable is [NonParallelizable];
// the rules are in docs/building.md.
[assembly: Parallelizable(ParallelScope.Fixtures)]
[assembly: LevelOfParallelism(8)]
