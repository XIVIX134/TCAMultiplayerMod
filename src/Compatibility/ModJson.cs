using System.Globalization;
using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace TCAMultiplayer.Compatibility
{
    internal static class ModJson
    {
        // Another plugin may change JsonConvert.DefaultSettings. Network data must never
        // inherit type activation, naming rules or date conversions from those globals.
        private static JsonSerializer Create() => JsonSerializer.Create(new JsonSerializerSettings {
            TypeNameHandling = TypeNameHandling.None, MetadataPropertyHandling = MetadataPropertyHandling.Ignore,
            DateParseHandling = DateParseHandling.None, MaxDepth = 32, Culture = CultureInfo.InvariantCulture });
        internal static string Serialize(object value)
        {
            using (var text = new StringWriter(CultureInfo.InvariantCulture))
            using (var writer = new JsonTextWriter(text)) { Create().Serialize(writer, value); return text.ToString(); }
        }
        internal static JObject Parse(string value)
        {
            using (var text = new StringReader(value))
            using (var reader = new JsonTextReader(text) { DateParseHandling = DateParseHandling.None, MaxDepth = 32 })
                return JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
        }
        internal static T Convert<T>(JObject value) => value.ToObject<T>(Create());
    }
}
