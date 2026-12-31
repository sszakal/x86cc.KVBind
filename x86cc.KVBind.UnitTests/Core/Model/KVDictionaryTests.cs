using System.Text.Json;
using AwesomeAssertions;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.UnitTests.Core;

public class KVDictionaryTests
{
    public static TheoryData<int> Seeds => [.. Enumerable.Range(1, 40)];

    // The two-level store must behave exactly as the flat dictionary it stands for.
    [Theory]
    [MemberData(nameof(Seeds))]
    public void AnyOperations_GiveTheSameResultAsAFlatDictionary(int seed)
    {
        var random = new Random(seed);
        var flat = new Dictionary<string, KVValue>(StringComparer.Ordinal);
        var store = new KVDictionary();
        var copies = new List<(KVDictionary Store, Dictionary<string, KVValue> Flat)>();

        for (var step = 0; step < 600; step++)
        {
            var path = Path(random);
            switch (random.Next(12))
            {
                case < 7:
                    KVValue value = random.Next(12) switch { 0 => KVValue.Tombstone, 1 => KVValue.Replaced, _ => new KVValue<int>(random.Next(50)) };
                    store[path] = flat[path] = value;
                    break;
                case 7 or 8:
                    store.Remove(path).Should().Be(flat.Remove(path));
                    break;
                case 9:
                    var keep = random.Next(2) == 0 ? path + "/$type" : null;
                    store.RemoveUnder(path, keep);
                    foreach (var key in flat.Keys.Where(key => Under(key, path) && key != keep).ToList()) flat.Remove(key);
                    break;
                case 10:
                    // Continue on the copy or on the original; the other one must not change any more.
                    var copy = new KVDictionary(store);
                    copies.Add(random.Next(2) == 0 ? (store, new(flat, StringComparer.Ordinal)) : (copy, new(flat, StringComparer.Ordinal)));
                    if (copies[^1].Store == store) store = copy;
                    break;
                default:
                    store.KeysUnder(path).Should().BeEquivalentTo(flat.Keys.Where(key => Under(key, path)));
                    store.ContainsUnder(path).Should().Be(flat.Keys.Any(key => Under(key, path)));
                    break;
            }

            store.TryGetValue(path, out var found).Should().Be(flat.TryGetValue(path, out var expected));
            found.Should().Be(expected);
            store.Count.Should().Be(flat.Count);
            store.CoverOf(path).Should().Be(Cover(flat, path));
        }

        AssertSame(store, flat);
        copies.ForEach(pair => AssertSame(pair.Store, pair.Flat));
    }

    [Theory]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(200)]
    public void AParentWithManyFields_KeepsThemAll_AcrossTheSwitchToADictionary(int fields)
    {
        var store = new KVDictionary();
        for (var i = 0; i < fields; i++) store[$"Group/F{i}"] = new KVValue<int>(i);
        store["Group/F0"] = new KVValue<int>(-1);
        var copy = new KVDictionary(store);
        copy.Remove("Group/F1").Should().BeTrue();
        copy["Group/Extra"] = "x";

        store.Count.Should().Be(fields);
        copy.Count.Should().Be(fields);
        store["Group/F0"].Value.Should().Be(-1);
        store["Group/F1"].Value.Should().Be(1, "the copy's changes do not reach the original");
        store.ContainsKey("Group/Extra").Should().BeFalse();
        store.Keys.Should().HaveCount(fields).And.OnlyHaveUniqueItems();
    }

    [Fact]
    public void Json_IsOneFlatObjectOfFullPaths()
    {
        var store = new KVDictionary { ["Title"] = "Pump", ["Items/i1/Name"] = "é \"q\"", ["Items/i1"] = KVValue.Tombstone };

        var json = JsonSerializer.Serialize(store);

        using var document = JsonDocument.Parse(json);
        document.RootElement.EnumerateObject().Select(property => property.Name).Should().BeEquivalentTo("Title", "Items/i1/Name", "Items/i1");
        AssertSame(JsonSerializer.Deserialize<KVDictionary>(json)!, new(store, StringComparer.Ordinal));
    }

    [Fact]
    public void Json_WithVeryLongAndEscapedPaths_RoundTrips()
    {
        var store = new KVDictionary { [string.Join('/', Enumerable.Repeat("Segment", 200))] = "deep", [new string('x', 700)] = "long" };

        AssertSame(JsonSerializer.Deserialize<KVDictionary>(JsonSerializer.Serialize(store))!, new(store, StringComparer.Ordinal));
        JsonSerializer.Deserialize<KVDictionary>("""{"Items\/i1\/Na\u006De":{"t":"s","v":"x"}}""")!["Items/i1/Name"].Value.Should().Be("x");
    }

    // Far deeper than any model: the tree is walked recursively.
    [Fact]
    public void AVeryDeepPath_IsStoredCopiedAndRemoved()
    {
        var path = string.Join('/', Enumerable.Repeat("n", 1000));
        var store = new KVDictionary { [path] = "deep", ["n/x"] = "kept" };
        var copy = new KVDictionary(store);

        AssertSame(JsonSerializer.Deserialize<KVDictionary>(JsonSerializer.Serialize(store))!, new(store, StringComparer.Ordinal));
        copy.RemoveUnder("n/n");

        copy.Keys.Should().Equal("n/x");
        store[path].Value.Should().Be("deep");
    }

    [Fact]
    public void MissingAndInvalidPaths_AreReported()
    {
        var store = new KVDictionary { ["a/b"] = "x", ["c"] = "root" };

        ((Action)(() => _ = store["a"])).Should().Throw<KeyNotFoundException>();
        ((Action)(() => store.Add("a/b", "y"))).Should().Throw<ArgumentException>();
        ((Action)(() => store["/a"] = "y")).Should().Throw<ArgumentException>("it could not be told apart from 'a'");
        store.ContainsKey("/c").Should().BeFalse();
        store.Remove("/c").Should().BeFalse();
    }

    [Fact]
    public void AddingOrRemovingWhileEnumerating_Fails_InsteadOfMissingEntries()
    {
        var store = new KVDictionary { ["a"] = "1", ["b"] = "2", ["Items/i1/Name"] = "3" };

        ((Action)(() => { foreach (var path in store.Keys) store[path + "x"] = "new"; })).Should().Throw<InvalidOperationException>();
        ((Action)(() => { foreach (var path in store.Keys) store.Remove(path); })).Should().Throw<InvalidOperationException>();
        ((Action)(() => { foreach (var path in store.Keys) store[path] = "replaced"; })).Should().NotThrow("replacing a value does not move anything");
    }

    [Fact]
    public void ADeletion_IsListedBeforeWhatWasWrittenBeneathItAgain()
    {
        var store = new KVDictionary { ["Items/i1/Parts/p1/Name"] = "new", ["Items/i1/Name"] = "new", ["Items/i1"] = KVValue.Tombstone };

        store.Keys.First().Should().Be("Items/i1");
        JsonSerializer.Serialize(store).Should().StartWith("""{"Items/i1":""");
    }

    // As a cache would use it: many requests copy one loaded snapshot at the same time and edit their copy.
    [Fact]
    public void ManyThreads_CopyingAndEditingOneSnapshot_NeverDisturbItOrEachOther()
    {
        var source = new KVDictionary();
        for (var i = 0; i < 60; i++)
        {
            for (var p = 0; p < 5; p++) source[$"Items/i{i}/Parts/p{p}/Name"] = new KVValue<int>((i * 100) + p);
        }

        var expected = new Dictionary<string, KVValue>(source, StringComparer.Ordinal);
        Parallel.For(0, 400, seed =>
        {
            var random = new Random(seed);
            var mine = new Dictionary<string, KVValue>(expected, StringComparer.Ordinal);
            var copy = new KVDictionary(source);
            for (var step = 0; step < 60; step++)
            {
                var item = $"Items/i{random.Next(70)}";
                if (random.Next(4) == 0)
                {
                    copy.RemoveUnder(item);
                    foreach (var key in mine.Keys.Where(key => Under(key, item)).ToList()) mine.Remove(key);
                }
                else
                {
                    var path = $"{item}/Parts/p{random.Next(7)}/Name";
                    copy[path] = mine[path] = new KVValue<int>(seed);
                }

                source.TryGetValue("Items/i7/Parts/p3/Name", out var untouched).Should().BeTrue();
                untouched!.Value.Should().Be(703);
            }

            AssertSame(copy, mine);
        });

        AssertSame(source, expected);
    }

    private static KVDictionary.Cover Cover(Dictionary<string, KVValue> flat, string path)
    {
        var parts = path.Split('/');
        var above = Enumerable.Range(1, parts.Length - 1).Select(count => flat.GetValueOrDefault(string.Join('/', parts.Take(count)))).ToList();
        if (above.Append(flat.GetValueOrDefault(path)).Any(value => value == KVValue.Tombstone)) return KVDictionary.Cover.Deleted;
        return above.Any(value => value == KVValue.Replaced) ? KVDictionary.Cover.Replaced : KVDictionary.Cover.None;
    }

    private static void AssertSame(KVDictionary store, Dictionary<string, KVValue> flat)
    {
        store.Count.Should().Be(flat.Count);
        store.OrderBy(entry => entry.Key, StringComparer.Ordinal).Should().Equal(flat.OrderBy(entry => entry.Key, StringComparer.Ordinal));
    }

    private static bool Under(string key, string path) => key == path || key.StartsWith(path + "/", StringComparison.Ordinal);

    // Few enough names to collide often; "Many" grows past the list size.
    private static string Path(Random random) => random.Next(5) switch
    {
        0 => $"F{random.Next(4)}",
        1 => $"Items/i{random.Next(4)}",
        2 => $"Many/f{random.Next(40)}",
        3 => $"Items/i{random.Next(4)}/{(random.Next(2) == 0 ? "$type" : "Name")}",
        _ => $"Items/i{random.Next(4)}/Parts/p{random.Next(3)}/N{random.Next(3)}",
    };
}
