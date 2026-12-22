global using Xunit;

// Tests share THEMIFY_DATA_DIR (process-wide), so they run one at a time.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
