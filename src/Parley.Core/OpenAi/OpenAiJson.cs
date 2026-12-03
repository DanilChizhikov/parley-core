using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Parley.Core.OpenAi
{
    internal static class OpenAiJson
    {
        public static JObject? GetPrimaryChoice(JObject chunk)
        {
            if (chunk["choices"] is not JArray choices)
            {
                return null;
            }

            for (var i = 0; i < choices.Count; i++)
            {
                if (choices[i] is JObject choice && ((int?)choice["index"] ?? i) == 0)
                {
                    return choice;
                }
            }

            return null;
        }

        public static JObject ParseObject(string json)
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
