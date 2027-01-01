namespace x86cc.KVBind.Core.Model;

// The type of a collection item or nested node, stored with its fields at "<object>/$type".
internal static class KVTypeToken
{
    public const string Key = "$type";

    public static string PathFor(string objectPath) => KVPath.Combine(objectPath, Key);

    public static string? Read(KVModel model) => model.Get<string?>(Key);

    public static void Write(KVModel model, string typeToken) => model.Set(Key, typeToken);
}
