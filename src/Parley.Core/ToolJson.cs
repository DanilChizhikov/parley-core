using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Parley.Core
{
    internal static class ToolJson
    {
        internal static JObject ParseObject(string json)
        {
            using var text = new StringReader(json);
            using var reader = new JsonTextReader(text) { DateParseHandling = DateParseHandling.None };
            var settings = new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error };
            var result = JObject.Load(reader, settings);
            if (reader.Read())
            {
                throw new JsonReaderException("Unexpected data after JSON object.");
            }

            return result;
        }
    }
}
