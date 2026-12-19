using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Microsoft.Extensions.Logging;

namespace TVHeadEnd.HTSP
{
    public class HTSMessage
    {
        /// <summary>
        /// The highest HTSP protocol version this client understands.
        /// </summary>
        /// <remarks>
        /// TVHeadend negotiates <c>min(server version, requested version)</c>, so this value is
        /// an upper bound: older servers simply agree on their own version and newer ones are
        /// held at this one. It therefore has to be the newest version whose behaviour the
        /// client actually handles, because the server withholds every field gated above it.
        /// </remarks>
        public const long HtspVersion = 44;
        private const byte HmfMap = 1;
        private const byte HmfS64 = 2;
        private const byte HmfStr = 3;
        private const byte HmfBin = 4;
        private const byte HmfList = 5;

        private readonly Dictionary<string, object> _dict;
        private ILogger<HTSMessage>? _logger;

        public HTSMessage()
        {
            _dict = new Dictionary<string, object>();
        }

        public string Method
        {
            get
            {
                return GetString("method", string.Empty) ?? string.Empty;
            }

            set
            {
                _dict["method"] = value;
            }
        }

        public void PutField(string name, object value)
        {
            if (value != null)
            {
                _dict[name] = value;
            }
        }

        internal HTSMessage Merge(HTSMessage update)
        {
            var merged = new HTSMessage();
            foreach (var field in _dict)
            {
                merged.PutField(field.Key, field.Value);
            }

            foreach (var field in update)
            {
                merged.PutField(field.Key, field.Value);
            }

            return merged;
        }

        public void RemoveField(string name)
        {
            _dict.Remove(name);
        }

        public Dictionary<string, object>.Enumerator GetEnumerator()
        {
            return _dict.GetEnumerator();
        }

        public bool ContainsField(string name)
        {
            return _dict.ContainsKey(name);
        }

        public System.Numerics.BigInteger GetBigInteger(string name)
        {
            try
            {
                return (System.Numerics.BigInteger)_dict[name];
            }
            catch (InvalidCastException)
            {
                _logger?.LogCritical(
                    "[TVHclient] Caught InvalidCastException for field name '{Name}'. Expected 'System.Numerics.BigInteger' but got '{Type}'",
                    name,
                    _dict[name].GetType());
                throw;
            }
        }

        public long GetLong(string name)
        {
            return (long)GetBigInteger(name);
        }

        public long GetLong(string name, long std)
        {
            if (!ContainsField(name))
            {
                return std;
            }

            return GetLong(name);
        }

        public int GetInt(string name)
        {
            return (int)GetBigInteger(name);
        }

        public int GetInt(string name, int std)
        {
            if (!ContainsField(name))
            {
                return std;
            }

            return GetInt(name);
        }

        public string? GetString(string name, string? std)
        {
            return _dict.TryGetValue(name, out var value) ? value.ToString() : std;
        }

        public string? GetString(string name)
        {
            object obj = _dict[name];
            if (obj == null)
            {
                return null;
            }

            return obj.ToString();
        }

        public IList GetList(string name)
        {
            return (IList)_dict[name];
        }

        public byte[] GetByteArray(string name)
        {
            return (byte[])_dict[name];
        }

        public byte[] BuildBytes()
        {
            byte[] data = SerializeBinary(_dict);
            byte[] buf = new byte[data.Length + 4];
            BinaryPrimitives.WriteInt32BigEndian(buf, data.Length);
            data.CopyTo(buf, 4);
            return buf;
        }

        public override string ToString()
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("\nHTSMessage:\n");
            sb.Append("  <dump>\n");
            sb.Append(GetValueString(_dict, "    "));
            sb.Append("  </dump>\n\n");
            return sb.ToString();
        }

        private string GetValueString(object? value, string pad)
        {
            if (value is byte[])
            {
                StringBuilder sb = new StringBuilder();
                byte[] bVal = (byte[])value;
                for (int ii = 0; ii < bVal.Length; ii++)
                {
                    sb.Append(bVal[ii]);
                    // sb.Append(" (" + Convert.ToString(bVal[ii], 2).PadLeft(8, '0') + ")");
                    sb.Append(", ");
                }

                return sb.ToString();
            }
            else if (value is IDictionary)
            {
                StringBuilder sb = new StringBuilder();
                IDictionary dictVal = (IDictionary)value;
                foreach (object key in dictVal.Keys)
                {
                    object? currValue = dictVal[key];
                    sb.Append(pad + key + " : " + GetValueString(currValue, pad + "  ") + "\n");
                }

                return sb.ToString();
            }
            else if (value is ICollection)
            {
                StringBuilder sb = new StringBuilder();
                ICollection colVal = (ICollection)value;
                foreach (object tmpObj in colVal)
                {
                    sb.Append(GetValueString(tmpObj, pad) + ", ");
                }

                return sb.ToString();
            }

            return string.Empty + value;
        }

        private byte[] SerializeBinary(IDictionary map)
        {
            using var buffer = new MemoryStream();
            foreach (object key in map.Keys)
            {
                object? value = map[key];
                byte[] sub = SerializeBinary(key.ToString() ?? string.Empty, value);
                buffer.Write(sub);
            }

            return buffer.ToArray();
        }

        private byte[] SerializeBinary(ICollection list)
        {
            using var buffer = new MemoryStream();
            foreach (object value in list)
            {
                byte[] sub = SerializeBinary(string.Empty, value);
                buffer.Write(sub);
            }

            return buffer.ToArray();
        }

        private byte[] SerializeBinary(string name, object? value)
        {
            byte[] bName = GetBytes(name);
            if (bName.Length > byte.MaxValue)
            {
                throw new IOException("HTSP field name exceeds 255 UTF-8 bytes");
            }

            byte[] bData = Array.Empty<byte>();
            byte type;

            if (value is string)
            {
                type = HTSMessage.HmfStr;
                bData = GetBytes((string)value);
            }
            else if (value is System.Numerics.BigInteger)
            {
                type = HTSMessage.HmfS64;
                bData = ToByteArray((System.Numerics.BigInteger)value);
            }
            else if (value is int?)
            {
                type = HTSMessage.HmfS64;
                bData = ToByteArray((int)value);
            }
            else if (value is long?)
            {
                type = HTSMessage.HmfS64;
                bData = ToByteArray((long)value);
            }
            else if (value is byte[])
            {
                type = HTSMessage.HmfBin;
                bData = (byte[])value;
            }
            else if (value is HTSMessage nested)
            {
                type = HmfMap;
                bData = SerializeBinary(nested._dict);
            }
            else if (value is IDictionary)
            {
                type = HTSMessage.HmfMap;
                bData = SerializeBinary((IDictionary)value);
            }
            else if (value is ICollection)
            {
                type = HTSMessage.HmfList;
                bData = SerializeBinary((ICollection)value);
            }
            else if (value == null)
            {
                throw new IOException("[TVHclient] HTSPMessage.getValueString: HTSP doesn't support null values");
            }
            else
            {
                throw new IOException("[TVHclient] HTSPMessage.getValueString: unhandled class for " + name + ": " + value + " (" + value.GetType().Name + ")");
            }

            byte[] buf = new byte[1 + 1 + 4 + bName.Length + bData.Length];
            buf[0] = type;
            buf[1] = unchecked((byte)(bName.Length & 0xFF));
            buf[2] = unchecked((byte)((bData.Length >> 24) & 0xFF));
            buf[3] = unchecked((byte)((bData.Length >> 16) & 0xFF));
            buf[4] = unchecked((byte)((bData.Length >> 8) & 0xFF));
            buf[5] = unchecked((byte)(bData.Length & 0xFF));

            Array.Copy(bName, 0, buf, 6, bName.Length);
            Array.Copy(bData, 0, buf, 6 + bName.Length, bData.Length);

            return buf;
        }

        private static byte[] ToByteArray(System.Numerics.BigInteger big)
        {
            Span<byte> bytes = stackalloc byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(bytes, (long)big);
            int length = bytes.Length;
            while (length > 1 && bytes[length - 1] == 0)
            {
                length--;
            }

            return bytes[..length].ToArray();
        }

        public static HTSMessage? Parse(byte[] data, ILogger<HTSMessage> logger)
        {
            if (data.Length < 4)
            {
                logger.LogError("[TVHclient] HTSMessage.parse(byte[]): didn't receive enough data");
                return null;
            }

            long len = UIntToLong(data[0], data[1], data[2], data[3]);
            // Message not fully read
            if (data.Length < len + 4)
            {
                logger.LogError("[TVHclient] HTSMessage.parse(byte[]): didn't receive enough data for len: {Len}", len);
                return null;
            }

            return ParsePayload(data.AsSpan(4, (int)len), logger);
        }

        internal static HTSMessage ParsePayload(ReadOnlySpan<byte> data, ILogger<HTSMessage> logger)
        {
            var message = new HTSMessage { _logger = logger };
            ReadFields(data, message, null);
            return message;
        }

        public static long UIntToLong(byte b1, byte b2, byte b3, byte b4)
        {
            long i = 0;
            i <<= 8;
            i ^= b1 & 0xFF;
            i <<= 8;
            i ^= b2 & 0xFF;
            i <<= 8;
            i ^= b3 & 0xFF;
            i <<= 8;
            i ^= b4 & 0xFF;
            return i;
        }

        // Reuse only known protocol keys. Arbitrary names and metadata are never interned.
        private static string FieldName(ReadOnlySpan<byte> name)
        {
            return name.Length switch
            {
                4 when name.SequenceEqual("stop"u8) => "stop",
                5 when name.SequenceEqual("start"u8) => "start",
                5 when name.SequenceEqual("title"u8) => "title",
                5 when name.SequenceEqual("image"u8) => "image",
                7 when name.SequenceEqual("summary"u8) => "summary",
                7 when name.SequenceEqual("eventId"u8) => "eventId",
                8 when name.SequenceEqual("subtitle"u8) => "subtitle",
                9 when name.SequenceEqual("channelId"u8) => "channelId",
                9 when name.SequenceEqual("episodeId"u8) => "episodeId",
                10 when name.SequenceEqual("firstAired"u8) => "firstAired",
                10 when name.SequenceEqual("starRating"u8) => "starRating",
                11 when name.SequenceEqual("description"u8) => "description",
                11 when name.SequenceEqual("nextEventId"u8) => "nextEventId",
                11 when name.SequenceEqual("contentType"u8) => "contentType",
                12 when name.SequenceEqual("serieslinkId"u8) => "serieslinkId",
                12 when name.SequenceEqual("seasonNumber"u8) => "seasonNumber",
                13 when name.SequenceEqual("serieslinkUri"u8) => "serieslinkUri",
                13 when name.SequenceEqual("episodeNumber"u8) => "episodeNumber",
                _ => Encoding.UTF8.GetString(name)
            };
        }

        private static void ReadFields(ReadOnlySpan<byte> data, HTSMessage? map, List<object>? list, int depth = 0)
        {
            if (depth > 64)
            {
                throw new IOException("Excessive HTSP nesting");
            }

            while (!data.IsEmpty)
            {
                if (data.Length < 6)
                {
                    throw new IOException("Truncated HTSP field");
                }

                byte type = data[0];
                int nameLength = data[1];
                int length = BinaryPrimitives.ReadInt32BigEndian(data[2..]);
                data = data[6..];
                if (length < 0 || length > data.Length - nameLength)
                {
                    throw new IOException("Invalid HTSP field length");
                }

                var value = data.Slice(nameLength, length);
                object item;
                switch (type)
                {
                    case HmfStr:
                        item = Encoding.UTF8.GetString(value);
                        break;
                    case HmfBin:
                        item = value.ToArray();
                        break;
                    case HmfS64 when length <= 8:
                        item = new System.Numerics.BigInteger(value, isUnsigned: length < 8);
                        break;
                    case HmfMap:
                        var nested = new HTSMessage();
                        // Adjacent maps in a list (especially guide events) usually share a schema.
                        if (list is { Count: > 0 } && list[^1] is HTSMessage previous)
                        {
                            nested._dict.EnsureCapacity(Math.Min(previous._dict.Count, 32));
                        }

                        ReadFields(value, nested, null, depth + 1);
                        item = nested;
                        break;
                    case HmfList:
                        var children = new List<object>();
                        ReadFields(value, null, children, depth + 1);
                        item = children;
                        break;
                    default:
                        throw new IOException("Invalid HTSP field type or size");
                }

                if (list != null)
                {
                    list.Add(item);
                }
                else
                {
                    map!.PutField(FieldName(data[..nameLength]), item);
                }

                data = data[(nameLength + length)..];
            }
        }

        private byte[] GetBytes(string s)
        {
            System.Text.Encoding encoding = System.Text.Encoding.UTF8;
            byte[] bytes = new byte[encoding.GetByteCount(s)];
            encoding.GetBytes(s, 0, s.Length, bytes, 0);
            return bytes;
        }
    }
}
