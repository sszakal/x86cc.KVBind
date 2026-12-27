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
                    KVValue value = random.Next(6) == 0 ? KVValue.Tombstone : new KVValue<int>(random.Next(50));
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
