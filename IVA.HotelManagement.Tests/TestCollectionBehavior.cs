using Xunit;

// PostgreSQL integration tests create and migrate separate databases. Running
// their migrations concurrently exhausts the local PostgreSQL lock memory.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
