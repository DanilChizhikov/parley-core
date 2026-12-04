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

        public static JObject ParseObject(string json) => ToolJson.ParseObject(json);
    }
}
