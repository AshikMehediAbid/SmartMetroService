using Xunit;

// The DB test classes (AuthFlowTests, StationAuthorizationTests, DatabaseSeederTests) each call EnsureDeleted() and
// EnsureCreated() on the same database, and none is in a collection, so xUnit would run them side by side.
// Running the test assembly serially stops them deleting each other's database mid-test.
// This is a stopgap for known gap G3 (tests share one database). Per-test or per-class databases close it for real.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
