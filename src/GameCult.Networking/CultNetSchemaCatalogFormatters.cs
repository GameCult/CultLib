#nullable enable
using System;
using MessagePack;
using MessagePack.Formatters;

namespace GameCult.Networking
{
    // The catalog request and descriptor write every key their older shape wrote, and add one key only when it carries a value:
    // includeMembers when true, members when set. A peer that never asked therefore receives exactly the bytes it always did.
    // MessagePack's generated formatter writes every [Key] (nil for unset), so these two types write their own map.

    internal sealed class CultNetSchemaCatalogRequestFormatter : IMessagePackFormatter<CultNetSchemaCatalogRequestMessage?>
    {
        public void Serialize(ref MessagePackWriter writer, CultNetSchemaCatalogRequestMessage? value, MessagePackSerializerOptions options)
        {
            if (value == null)
            {
                writer.WriteNil();
                return;
            }

            writer.WriteMapHeader(value.IncludeMembers ? 6 : 5);
            writer.Write("schemaVersion");
            writer.Write(value.SchemaVersion);
            writer.Write("messageId");
            writer.Write(value.MessageId);
            writer.Write("includeSchemaJson");
            writer.Write(value.IncludeSchemaJson);
            writer.Write("schemaIds");
            WriteStrings(ref writer, value.SchemaIds);
            writer.Write("kinds");
            WriteStrings(ref writer, value.Kinds);
            if (value.IncludeMembers)
            {
                writer.Write("includeMembers");
                writer.Write(true);
            }
        }

        public CultNetSchemaCatalogRequestMessage? Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            if (reader.TryReadNil()) return null;
            options.Security.DepthStep(ref reader);
            try
            {
                var value = new CultNetSchemaCatalogRequestMessage();
                var count = reader.ReadMapHeader();
                for (var i = 0; i < count; i++)
                {
                    switch (reader.ReadString())
                    {
                        case "schemaVersion": value.SchemaVersion = reader.ReadString() ?? string.Empty; break;
                        case "messageId": value.MessageId = reader.ReadString() ?? string.Empty; break;
                        case "includeSchemaJson": value.IncludeSchemaJson = !reader.TryReadNil() && reader.ReadBoolean(); break;
                        case "schemaIds": value.SchemaIds = ReadStrings(ref reader); break;
                        case "kinds": value.Kinds = ReadStrings(ref reader); break;
                        case "includeMembers": value.IncludeMembers = !reader.TryReadNil() && reader.ReadBoolean(); break;
                        default: reader.Skip(); break;
                    }
                }

                return value;
            }
            finally
            {
                reader.Depth--;
            }
        }

        internal static void WriteStrings(ref MessagePackWriter writer, string[]? values)
        {
            if (values == null)
            {
                writer.WriteNil();
                return;
            }

            writer.WriteArrayHeader(values.Length);
            foreach (var value in values) writer.Write(value);
        }

        internal static string[]? ReadStrings(ref MessagePackReader reader)
        {
            if (reader.TryReadNil()) return null;
            var count = reader.ReadArrayHeader();
            var values = new string[count];
            for (var i = 0; i < count; i++) values[i] = reader.ReadString() ?? string.Empty;
            return values;
        }
    }

    internal sealed class CultNetSchemaDescriptorFormatter : IMessagePackFormatter<CultNetSchemaDescriptor?>
    {
        public void Serialize(ref MessagePackWriter writer, CultNetSchemaDescriptor? value, MessagePackSerializerOptions options)
        {
            if (value == null)
            {
                writer.WriteNil();
                return;
            }

            writer.WriteMapHeader(value.Members != null ? 9 : 8);
            writer.Write("schemaId");
            writer.Write(value.SchemaId);
            writer.Write("kind");
            writer.Write(value.Kind);
            writer.Write("schemaVersion");
            writer.Write(value.SchemaVersion);
            writer.Write("documentType");
            writer.Write(value.DocumentType);
            writer.Write("title");
            writer.Write(value.Title);
            writer.Write("wireContracts");
            CultNetSchemaCatalogRequestFormatter.WriteStrings(ref writer, value.WireContracts);
            writer.Write("contentHash");
            writer.Write(value.ContentHash);
            writer.Write("schemaJson");
            writer.Write(value.SchemaJson);
            if (value.Members != null)
            {
                writer.Write("members");
                options.Resolver.GetFormatterWithVerify<CultNetSchemaMember[]>().Serialize(ref writer, value.Members, options);
            }
        }

        public CultNetSchemaDescriptor? Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            if (reader.TryReadNil()) return null;
            options.Security.DepthStep(ref reader);
            try
            {
                var value = new CultNetSchemaDescriptor();
                var count = reader.ReadMapHeader();
                for (var i = 0; i < count; i++)
                {
                    switch (reader.ReadString())
                    {
                        case "schemaId": value.SchemaId = reader.ReadString() ?? string.Empty; break;
                        case "kind": value.Kind = reader.ReadString() ?? string.Empty; break;
                        case "schemaVersion": value.SchemaVersion = reader.ReadString(); break;
                        case "documentType": value.DocumentType = reader.ReadString(); break;
                        case "title": value.Title = reader.ReadString(); break;
                        case "wireContracts": value.WireContracts = CultNetSchemaCatalogRequestFormatter.ReadStrings(ref reader) ?? Array.Empty<string>(); break;
                        case "contentHash": value.ContentHash = reader.ReadString() ?? string.Empty; break;
                        case "schemaJson": value.SchemaJson = reader.ReadString(); break;
                        case "members":
                            value.Members = options.Resolver.GetFormatterWithVerify<CultNetSchemaMember[]>().Deserialize(ref reader, options);
                            break;
                        default: reader.Skip(); break;
                    }
                }

                return value;
            }
            finally
            {
                reader.Depth--;
            }
        }
    }
}
