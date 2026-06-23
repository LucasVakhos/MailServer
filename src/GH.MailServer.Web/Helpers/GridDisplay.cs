using System;
using System.Reflection;
using System.Linq;
using System.Collections;

namespace GH.MailServer.Web.Helpers;

public static class GridDisplay
{
    public static T As<T>(object? item) where T : class => item as T ?? throw new InvalidCastException($"Grid row is not {typeof(T).Name}.");

    public static object? Value(object? item, string name)
    {
        if (item is null || string.IsNullOrWhiteSpace(name))
            return null;

        var property = item.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase);
        return property?.GetValue(item);
    }

    public static string Text(object? item, string name)
    {
        var value = Value(item, name);
        return value?.ToString() ?? string.Empty;
    }

    public static string Format(object? item, string name, string format)
    {
        var value = Value(item, name);
        return value switch
        {
            null => string.Empty,
            IFormattable formattable => formattable.ToString(format, null),
            _ => value.ToString() ?? string.Empty
        };
    }

    public static bool Bool(object? item, string name)
    {
        var value = Value(item, name);
        return value switch
        {
            bool b => b,
            string s when bool.TryParse(s, out var b) => b,
            int i => i != 0,
            _ => false
        };
    }

    public static string Local(object? item, string name, string format = "g")
    {
        var value = Value(item, name);
        return value switch
        {
            DateTimeOffset dto => dto.ToLocalTime().ToString(format),
            DateTime dt => dt.ToLocalTime().ToString(format),
            _ => value?.ToString() ?? string.Empty
        };
    }

    public static int Count(object? item, string name)
    {
        var value = Value(item, name);
        return value switch
        {
            ICollection collection => collection.Count,
            IEnumerable enumerable => enumerable.Cast<object>().Count(),
            _ => 0
        };
    }

    public static string Prefix(object? item, string name, int length)
    {
        var text = Text(item, name);
        return text.Length <= length ? text : text[..length];
    }

    public static T? Get<T>(object? item, string name)
    {
        var value = Value(item, name);
        if (value is null)
            return default;
        if (value is T typed)
            return typed;
        return (T)Convert.ChangeType(value, typeof(T));
    }
}
