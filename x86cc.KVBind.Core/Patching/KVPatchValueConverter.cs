using System;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace x86cc.KVBind.Core;

// Converts the value of a SET patch to the declared type of its field, so a patch can never store a value
// the typed property cannot read back. Patch values usually arrive from JSON, where a decimal field may be
// sent as an integer, a number in a string, or a JsonElement; lossy or meaningless conversions (1.5 into an
// int, text into a number, a number into a string) are rejected.
internal static class KVPatchValueConverter
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        IncludeFields = true, // the items of a tuple
        Converters = { new JsonStringEnumConverter() }
    };

    internal static object ConvertToFieldType(object value, Type fieldType, string fieldPath)
    {
        var targetType = Nullable.GetUnderlyingType(fieldType) ?? fieldType;
        var converted = Convert(value, targetType, fieldPath);

        // JSON accepts any number for an enum; only declared members (or, for [Flags], combinations of
        // them) are values the model can mean.
        if (targetType.IsEnum && !IsDeclaredEnumValue(targetType, converted))
        {
            throw new InvalidOperationException(
                $"Value '{System.Convert.ToString(converted, System.Globalization.CultureInfo.InvariantCulture)}' for field '{fieldPath}' is not a member of enum '{targetType.FullName}'.");
        }

        return converted;
    }

    // The same conversion without throwing: false when the value cannot be read as the field's type (or is
    // not a declared enum member).
    internal static bool TryConvertToFieldType(object value, Type fieldType, out object converted)
    {
        var targetType = Nullable.GetUnderlyingType(fieldType) ?? fieldType;
        if (targetType == typeof(object) || targetType.IsInstanceOfType(value))
        {
            converted = value;
        }
        else if (!(value is JsonElement element
                     ? TryDeserialize(element.GetRawText(), targetType, out converted)
                     : TryConvertClrValue(value, targetType, out converted)))
        {
            return false;
        }

        return !targetType.IsEnum || IsDeclaredEnumValue(targetType, converted);
    }

    private static bool IsDeclaredEnumValue(Type enumType, object value)
    {
        if (Enum.IsDefined(enumType, value))
        {
            return true;
        }

        if (!enumType.IsDefined(typeof(FlagsAttribute), inherit: false))
        {
            return false;
        }

        // A flags value is valid when every bit it sets belongs to some declared member.
        var bits = ToBits(value);
        var declared = 0UL;
        foreach (var member in Enum.GetValues(enumType))
        {
            declared |= ToBits(member);
        }

        return bits != 0 && (bits & ~declared) == 0;
    }

    private static ulong ToBits(object enumValue)
    {
        var underlying = System.Convert.ChangeType(enumValue, Enum.GetUnderlyingType(enumValue.GetType()), System.Globalization.CultureInfo.InvariantCulture);
        return underlying switch
        {
            sbyte or short or int or long => unchecked((ulong)System.Convert.ToInt64(underlying, System.Globalization.CultureInfo.InvariantCulture)),
            _ => System.Convert.ToUInt64(underlying, System.Globalization.CultureInfo.InvariantCulture)
        };
    }

    private static object Convert(object value, Type targetType, string fieldPath)
    {
        if (targetType == typeof(object) || targetType.IsInstanceOfType(value))
        {
            return value;
        }

        var isConverted = value is JsonElement element
            ? TryDeserialize(element.GetRawText(), targetType, out var converted)
            : TryConvertClrValue(value, targetType, out converted);
        if (isConverted)
        {
            return converted;
        }

        throw new InvalidOperationException(
            $"Value of type '{DescribeType(value)}' for field '{fieldPath}' cannot be converted to '{targetType.FullName}'.");
    }

    private static bool TryConvertClrValue(object value, Type targetType, out object converted)
    {
        if (TrySerialize(value, out var json) && TryDeserialize(json, targetType, out converted))
        {
            return true;
        }

        // A string may also carry raw JSON for a structured field, e.g. "[1,2]" for an int[].
        if (value is string text && TryDeserialize(text, targetType, out converted))
        {
            return true;
        }

        converted = null!;
        return false;
    }

    private static string DescribeType(object value)
        => value is JsonElement element ? $"JSON {element.ValueKind}" : value.GetType().FullName!;

    private static bool TrySerialize(object value, out string json)
    {
        try
        {
            json = JsonSerializer.Serialize(value, value.GetType(), JsonOptions);
            return true;
        }
        catch (NotSupportedException)
        {
            json = string.Empty;
            return false;
        }
    }

    private static bool TryDeserialize(string json, Type targetType, out object value)
    {
        try
        {
            var result = JsonSerializer.Deserialize(json, targetType, JsonOptions);
            value = result!;
            return result is not null;
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException or FormatException)
        {
            value = null!;
            return false;
        }
    }
}
