using NUnit.Framework;

// Fixtures run in parallel (tests inside one fixture stay sequential). A fixture that touches process-wide state is [NonParallelizable];
// the rules are in docs/building.md.
[assembly: Parallelizable(ParallelScope.Fixtures)]
[assembly: LevelOfParallelism(8)]
