using System.Reflection;

namespace x86cc.KVBind.Core;

public abstract record KVValidationProfile;

public sealed record KVDefaultValidationProfile : KVValidationProfile
{
    private KVDefaultValidationProfile()
    {
    }

    public static KVDefaultValidationProfile Instance { get; } = new();
}
