using System;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;

namespace Avalonia.Controls;

/// <summary>
/// Gives script results the same form on all backends, see <see cref="IWebView.InvokeScript"/>.
/// </summary>
internal static class ScriptResultHelper
{
    /// <summary>
    /// Converts the JSON form of a script result to the form returned from <see cref="IWebView.InvokeScript"/>.
    /// </summary>
    /// <param name="json">Output of JSON.stringify, or null if the value has no JSON form, like undefined.</param>
    /// <returns>Null for null, decoded text for a JSON string, and unchanged JSON for any other value.</returns>
    public static string? FromJson(string? json)
    {
        if (string.IsNullOrEmpty(json) || json == "null")
            return null;

        return json is ['"', .., '"'] ? DecodeString(json.AsSpan(1, json.Length - 2)) : json;
    }

    /// <summary>
    /// Wraps a script for backends that can return only strings, so it returns its result as JSON.
    /// </summary>
    public static string WrapWithJsonResult(string script)
    {
        // The nested direct eval runs in the global scope, so declarations in the script stay global.
        return "(function(r){return JSON.stringify(r)||'null';})(eval(\"" +
               JavaScriptEncoder.Default.Encode(script) + "\"))";
    }

    // System.Text.Json refuses to decode unpaired surrogates, which are valid in JavaScript strings.
    private static string DecodeString(ReadOnlySpan<char> text)
    {
        if (text.IndexOf('\\') < 0)
            return text.ToString();

        var builder = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '\\')
            {
                builder.Append(text[i]);
                continue;
            }

            var escape = text[++i];
            if (escape == 'u')
            {
                builder.Append((char)ushort.Parse(text.Slice(i + 1, 4), NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture));
                i += 4;
                continue;
            }

            builder.Append(escape switch
            {
                'b' => '\b',
                'f' => '\f',
                'n' => '\n',
                'r' => '\r',
                't' => '\t',
                _ => escape // Quote, backslash and slash
            });
        }

        return builder.ToString();
    }
}
