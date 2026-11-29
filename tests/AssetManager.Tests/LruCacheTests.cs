using AssetManager.Core.Caching;

namespace AssetManager.Tests;

public sealed class LruCacheTests
{
    [Fact]
    public void The_entry_used_longest_ago_is_evicted_first()
    {
        var cache = new LruCache<string, int>(2);
        cache.Set("a", 1);
        cache.Set("b", 2);
        Assert.True(cache.TryGet("a", out _)); // "a" is now the most recently used

        cache.Set("c", 3);                     // full: "b" goes

        Assert.False(cache.Contains("b"));
        Assert.True(cache.Contains("a"));
        Assert.True(cache.Contains("c"));
        Assert.Equal(2, cache.Count);
    }

    [Fact]
    public void Contains_does_not_count_as_a_use_but_TryGet_does()
    {
        var cache = new LruCache<string, int>(2);
        cache.Set("a", 1);
        cache.Set("b", 2);

        Assert.True(cache.Contains("a")); // peeking leaves "a" as the oldest
        cache.Set("c", 3);

        Assert.False(cache.Contains("a"));
        Assert.True(cache.Contains("b"));
    }

    [Fact]
    public void Setting_an_existing_key_replaces_the_value_without_growing()
    {
        var cache = new LruCache<string, int>(2, StringComparer.OrdinalIgnoreCase);
        cache.Set("a", 1);
        cache.Set("A", 10);

        Assert.Equal(1, cache.Count);
        Assert.True(cache.TryGet("a", out var value));
        Assert.Equal(10, value);
    }

    [Fact]
    public void It_stays_correct_when_many_threads_use_it()
    {
        var cache = new LruCache<int, int>(50);

        Parallel.For(0, 10_000, i =>
        {
            cache.Set(i % 200, i);
            cache.TryGet((i * 7) % 200, out _);
        });

        Assert.Equal(50, cache.Count);
    }

    [Fact]
    public void Clear_empties_the_cache()
    {
        var cache = new LruCache<string, int>(3);
        cache.Set("a", 1);
        cache.Clear();

        Assert.Equal(0, cache.Count);
        Assert.False(cache.Contains("a"));
    }
}
