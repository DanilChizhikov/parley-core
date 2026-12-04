using System;

namespace Parley.Core
{
    public sealed class TurnImage
    {
        private const int MaxImageBytes = 8 * 1024 * 1024;

        public string MediaType { get; }

        public ReadOnlyMemory<byte> Data { get; }

        public TurnImage(string mediaType, ReadOnlyMemory<byte> data)
        {
            if (mediaType is not ("image/png" or "image/jpeg" or "image/gif" or "image/webp"))
            {
                throw new ArgumentException("Unsupported image media type.", nameof(mediaType));
            }

            if (data.Length == 0 || data.Length > MaxImageBytes)
            {
                throw new ArgumentException("Image data must contain between 1 byte and 8 MiB.", nameof(data));
            }

            MediaType = mediaType;
            Data = data.ToArray();
        }

        internal string ToDataUrl()
        {
            var base64 = Convert.ToBase64String(Data.Span);
            return $"data:{MediaType};base64,{base64}";
        }
    }
}
