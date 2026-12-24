namespace Glacier.Formats.Parquet;

using System;
using System.Collections.Generic;
using System.IO;
using Glacier.Formats.Arrow;

internal enum ParquetNodeKind : byte
{
    Leaf = 0,
    Struct = 1,
    List = 2,
    Map = 3
}

internal sealed class ParquetSchemaNode
{
    public ParquetNodeKind Kind { get; init; }
    public string Name { get; init; } = string.Empty;
    public ArrowField ArrowField { get; init; } = null!;
    public SchemaElement Element { get; init; } = null!;
    public int MaxRepLevel { get; init; }
    public int MaxDefLevel { get; init; }
    public int PresentDefLevel { get; init; }
    public int RepeatedRepLevel { get; init; }
    public int RepeatedDefLevel { get; init; }
    public int LeafIndex { get; init; } = -1;
    public ParquetType PhysicalType { get; init; }
    public int TypeLength { get; init; }
    public List<string> PathInSchema { get; init; } = [];
    public List<ParquetSchemaNode> Children { get; init; } = [];
    public int FirstLeafIndex { get; set; }
    public int LeafCount { get; set; }
}

internal sealed class ParquetSchemaTree
{
    public ArrowSchema ArrowSchema { get; }
    public List<ParquetSchemaNode> TopLevelNodes { get; }
    public List<ParquetSchemaNode> Leaves { get; }
    public List<SchemaElement> FlatSchemaElements { get; }
    public bool IsFlat { get; }

    private ParquetSchemaTree(
        ArrowSchema arrowSchema,
        List<ParquetSchemaNode> topLevelNodes,
        List<ParquetSchemaNode> leaves,
        List<SchemaElement> flatSchemaElements,
        bool isFlat)
    {
        ArrowSchema = arrowSchema;
        TopLevelNodes = topLevelNodes;
        Leaves = leaves;
        FlatSchemaElements = flatSchemaElements;
        IsFlat = isFlat;
    }

    public static ParquetSchemaTree FromFileMetaData(IReadOnlyList<SchemaElement> schemaElements)
    {
        if (schemaElements.Count == 0)
        {
            return new ParquetSchemaTree(new ArrowSchema([]), [], [], [], true);
        }

        int cursor = 0;
        var root = schemaElements[cursor++];
        int rootChildren = root.NumChildren ?? (schemaElements.Count - 1);
        if (rootChildren < 0)
        {
            throw new InvalidDataException($"Invalid Parquet schema root NumChildren: {rootChildren}.");
        }

        var topNodes = new List<ParquetSchemaNode>(Math.Min(rootChildren, schemaElements.Count - cursor));
        var topFields = new List<ArrowField>(Math.Min(rootChildren, schemaElements.Count - cursor));
        var leaves = new List<ParquetSchemaNode>();
        var path = new List<string>();
        bool isFlat = true;

        for (int i = 0; i < rootChildren && cursor < schemaElements.Count; i++)
        {
            var node = ParseNode(schemaElements, ref cursor, repLevel: 0, defLevel: 0, path, leaves, ref isFlat);
            topNodes.Add(node);
            topFields.Add(node.ArrowField);
        }

        return new ParquetSchemaTree(new ArrowSchema(topFields), topNodes, leaves, [.. schemaElements], isFlat);
    }

    public static ParquetSchemaTree FromArrowSchema(ArrowSchema schema)
    {
        var elements = new List<SchemaElement>(schema.FieldCount + 1)
        {
            new() { Name = "schema", NumChildren = schema.FieldCount }
        };

        var topNodes = new List<ParquetSchemaNode>(schema.FieldCount);
        var leaves = new List<ParquetSchemaNode>();
        var path = new List<string>();
        bool isFlat = true;

        for (int i = 0; i < schema.FieldCount; i++)
        {
            var field = schema.GetField(i);
            var node = BuildWriteNode(field, repLevel: 0, defLevel: 0, FieldRepetitionType.Required, isTopOrStructChild: true, elements, path, leaves, ref isFlat);
            topNodes.Add(node);
        }

        return new ParquetSchemaTree(schema, topNodes, leaves, elements, isFlat);
    }

    private static ParquetSchemaNode ParseNode(
        IReadOnlyList<SchemaElement> elements,
        ref int cursor,
        int repLevel,
        int defLevel,
        List<string> path,
        List<ParquetSchemaNode> leaves,
        ref bool isFlat)
    {
        SchemaElement elem = elements[cursor++];
        var repType = elem.RepetitionType ?? FieldRepetitionType.Optional;
        bool isNullable = repType == FieldRepetitionType.Optional;
        int nextDef = defLevel + (repType != FieldRepetitionType.Required ? 1 : 0);
        int nextRep = repLevel + (repType == FieldRepetitionType.Repeated ? 1 : 0);

        path.Add(elem.Name);
        int firstLeaf = leaves.Count;

        if (!elem.NumChildren.HasValue || elem.NumChildren.Value == 0)
        {
            // Leaf column
            if (repType == FieldRepetitionType.Repeated)
            {
                isFlat = false;
                ArrowField elemField = MapLeafField(elem, isNullable: false);
                var leaf = new ParquetSchemaNode
                {
                    Kind = ParquetNodeKind.Leaf,
                    Name = elem.Name,
                    Element = elem,
                    ArrowField = elemField,
                    MaxRepLevel = nextRep,
                    MaxDefLevel = nextDef,
                    PresentDefLevel = nextDef,
                    LeafIndex = leaves.Count,
                    PhysicalType = elem.Type ?? ParquetType.ByteArray,
                    TypeLength = elem.TypeLength ?? 0,
                    PathInSchema = [.. path],
                    FirstLeafIndex = leaves.Count,
                    LeafCount = 1
                };
                leaves.Add(leaf);
                path.RemoveAt(path.Count - 1);

                return new ParquetSchemaNode
                {
                    Kind = ParquetNodeKind.List,
                    Name = elem.Name,
                    Element = elem,
                    ArrowField = ArrowField.List(elem.Name, elemField, isNullable: false),
                    MaxRepLevel = nextRep,
                    MaxDefLevel = nextDef,
                    PresentDefLevel = defLevel,
                    RepeatedRepLevel = nextRep,
                    RepeatedDefLevel = nextDef,
                    PathInSchema = [.. leaf.PathInSchema],
                    Children = [leaf],
                    FirstLeafIndex = firstLeaf,
                    LeafCount = 1
                };
            }

            if (nextDef > 1) isFlat = false;
            ArrowField leafField = MapLeafField(elem, isNullable);
            var leafNode = new ParquetSchemaNode
            {
                Kind = ParquetNodeKind.Leaf,
                Name = elem.Name,
                Element = elem,
                ArrowField = leafField,
                MaxRepLevel = nextRep,
                MaxDefLevel = nextDef,
                PresentDefLevel = nextDef,
                LeafIndex = leaves.Count,
                PhysicalType = elem.Type ?? ParquetType.ByteArray,
                TypeLength = elem.TypeLength ?? 0,
                PathInSchema = [.. path],
                FirstLeafIndex = leaves.Count,
                LeafCount = 1
            };
            leaves.Add(leafNode);
            path.RemoveAt(path.Count - 1);
            return leafNode;
        }

        // Group node
        isFlat = false;
        int childCount = elem.NumChildren.Value;
        if (childCount < 0)
        {
            throw new InvalidDataException($"Invalid Parquet schema element '{elem.Name}' NumChildren: {childCount}.");
        }
        bool isListGroup = elem.LogicalType?.Kind == ParquetLogicalTypeKind.List || elem.ConvertedType == 3;
        bool isMapGroup = elem.LogicalType?.Kind == ParquetLogicalTypeKind.Map || elem.ConvertedType is 1 or 2;

        if (isListGroup && childCount == 1)
        {
            SchemaElement repeatedElem = elements[cursor];
            if (repeatedElem.RepetitionType == FieldRepetitionType.Repeated && repeatedElem.NumChildren is 1)
            {
                // Standard 3-level LIST
                cursor++;
                path.Add(repeatedElem.Name);
                int repList = nextRep + 1;
                int defList = nextDef + 1;

                var itemNode = ParseNode(elements, ref cursor, repList, defList, path, leaves, ref isFlat);
                path.RemoveAt(path.Count - 1);
                path.RemoveAt(path.Count - 1);

                return new ParquetSchemaNode
                {
                    Kind = ParquetNodeKind.List,
                    Name = elem.Name,
                    Element = elem,
                    ArrowField = ArrowField.List(elem.Name, itemNode.ArrowField, isNullable),
                    MaxRepLevel = repList,
                    MaxDefLevel = defList,
                    PresentDefLevel = nextDef,
                    RepeatedRepLevel = repList,
                    RepeatedDefLevel = defList,
                    Children = [itemNode],
                    FirstLeafIndex = firstLeaf,
                    LeafCount = leaves.Count - firstLeaf
                };
            }
            else if (repeatedElem.RepetitionType == FieldRepetitionType.Repeated)
            {
                // Legacy 2-level LIST (repeated leaf or repeated multi-field struct)
                var inner = ParseNode(elements, ref cursor, nextRep, nextDef, path, leaves, ref isFlat);
                path.RemoveAt(path.Count - 1);

                if (inner.Kind == ParquetNodeKind.List)
                {
                    return new ParquetSchemaNode
                    {
                        Kind = ParquetNodeKind.List,
                        Name = elem.Name,
                        Element = elem,
                        ArrowField = ArrowField.List(elem.Name, inner.Children[0].ArrowField, isNullable),
                        MaxRepLevel = inner.MaxRepLevel,
                        MaxDefLevel = inner.MaxDefLevel,
                        PresentDefLevel = nextDef,
                        RepeatedRepLevel = inner.RepeatedRepLevel,
                        RepeatedDefLevel = inner.RepeatedDefLevel,
                        Children = inner.Children,
                        FirstLeafIndex = firstLeaf,
                        LeafCount = leaves.Count - firstLeaf
                    };
                }
            }
        }

        if (isMapGroup && childCount == 1)
        {
            SchemaElement repeatedKv = elements[cursor];
            if (repeatedKv.RepetitionType == FieldRepetitionType.Repeated && repeatedKv.NumChildren == 2)
            {
                cursor++;
                path.Add(repeatedKv.Name);
                int repMap = nextRep + 1;
                int defMap = nextDef + 1;

                var keyNode = ParseNode(elements, ref cursor, repMap, defMap, path, leaves, ref isFlat);
                var valNode = ParseNode(elements, ref cursor, repMap, defMap, path, leaves, ref isFlat);
                path.RemoveAt(path.Count - 1);
                path.RemoveAt(path.Count - 1);

                var entriesField = new ArrowField(repeatedKv.Name, ArrowType.Struct, isNullable: false, [keyNode.ArrowField, valNode.ArrowField]);
                var entriesNode = new ParquetSchemaNode
                {
                    Kind = ParquetNodeKind.Struct,
                    Name = repeatedKv.Name,
                    Element = repeatedKv,
                    ArrowField = entriesField,
                    MaxRepLevel = repMap,
                    MaxDefLevel = defMap,
                    PresentDefLevel = defMap,
                    Children = [keyNode, valNode],
                    FirstLeafIndex = firstLeaf,
                    LeafCount = leaves.Count - firstLeaf
                };

                return new ParquetSchemaNode
                {
                    Kind = ParquetNodeKind.Map,
                    Name = elem.Name,
                    Element = elem,
                    ArrowField = new ArrowField(elem.Name, ArrowType.Map, isNullable, [entriesField]),
                    MaxRepLevel = repMap,
                    MaxDefLevel = defMap,
                    PresentDefLevel = nextDef,
                    RepeatedRepLevel = repMap,
                    RepeatedDefLevel = defMap,
                    Children = [entriesNode],
                    FirstLeafIndex = firstLeaf,
                    LeafCount = leaves.Count - firstLeaf
                };
            }
        }

        // General Struct (or repeated Struct)
        int structCap = Math.Min(childCount, elements.Count - cursor);
        var structChildren = new List<ParquetSchemaNode>(structCap);
        var structFields = new List<ArrowField>(structCap);
        for (int c = 0; c < childCount && cursor < elements.Count; c++)
        {
            var child = ParseNode(elements, ref cursor, nextRep, nextDef, path, leaves, ref isFlat);
            structChildren.Add(child);
            structFields.Add(child.ArrowField);
        }

        path.RemoveAt(path.Count - 1);

        var structField = new ArrowField(elem.Name, ArrowType.Struct, isNullable && repType != FieldRepetitionType.Repeated, structFields);
        var structNode = new ParquetSchemaNode
        {
            Kind = ParquetNodeKind.Struct,
            Name = elem.Name,
            Element = elem,
            ArrowField = structField,
            MaxRepLevel = nextRep,
            MaxDefLevel = nextDef,
            PresentDefLevel = nextDef,
            Children = structChildren,
            FirstLeafIndex = firstLeaf,
            LeafCount = leaves.Count - firstLeaf
        };

        if (repType == FieldRepetitionType.Repeated)
        {
            return new ParquetSchemaNode
            {
                Kind = ParquetNodeKind.List,
                Name = elem.Name,
                Element = elem,
                ArrowField = ArrowField.List(elem.Name, structField, isNullable: false),
                MaxRepLevel = nextRep,
                MaxDefLevel = nextDef,
                PresentDefLevel = defLevel,
                RepeatedRepLevel = nextRep,
                RepeatedDefLevel = nextDef,
                Children = [structNode],
                FirstLeafIndex = firstLeaf,
                LeafCount = leaves.Count - firstLeaf
            };
        }

        return structNode;
    }

    private static ParquetSchemaNode BuildWriteNode(
        ArrowField field,
        int repLevel,
        int defLevel,
        FieldRepetitionType forcedRep,
        bool isTopOrStructChild,
        List<SchemaElement> elements,
        List<string> path,
        List<ParquetSchemaNode> leaves,
        ref bool isFlat)
    {
        FieldRepetitionType repType = isTopOrStructChild
            ? (field.IsNullable ? FieldRepetitionType.Optional : FieldRepetitionType.Required)
            : forcedRep;

        int nextDef = defLevel + (repType != FieldRepetitionType.Required ? 1 : 0);
        int nextRep = repLevel + (repType == FieldRepetitionType.Repeated ? 1 : 0);

        if (field.DataType.Id == ArrowTypeId.Struct)
        {
            isFlat = false;
            var groupElem = new SchemaElement
            {
                Name = field.Name,
                RepetitionType = repType,
                NumChildren = field.Children.Count
            };
            elements.Add(groupElem);
            path.Add(field.Name);
            int firstLeaf = leaves.Count;

            var childNodes = new List<ParquetSchemaNode>(field.Children.Count);
            for (int c = 0; c < field.Children.Count; c++)
            {
                childNodes.Add(BuildWriteNode(field.Children[c], nextRep, nextDef, FieldRepetitionType.Optional, true, elements, path, leaves, ref isFlat));
            }
            path.RemoveAt(path.Count - 1);

            return new ParquetSchemaNode
            {
                Kind = ParquetNodeKind.Struct,
                Name = field.Name,
                Element = groupElem,
                ArrowField = field,
                MaxRepLevel = nextRep,
                MaxDefLevel = nextDef,
                PresentDefLevel = nextDef,
                Children = childNodes,
                FirstLeafIndex = firstLeaf,
                LeafCount = leaves.Count - firstLeaf
            };
        }

        if (field.DataType.Id == ArrowTypeId.List)
        {
            isFlat = false;
            ArrowField elemField = field.Children.Count > 0 ? field.Children[0] : new ArrowField("element", ArrowType.Int32, isNullable: true);
            var outerElem = new SchemaElement
            {
                Name = field.Name,
                RepetitionType = repType,
                NumChildren = 1,
                ConvertedType = 3, // LIST
                LogicalType = new ParquetLogicalType { Kind = ParquetLogicalTypeKind.List }
            };
            elements.Add(outerElem);
            path.Add(field.Name);
            int firstLeaf = leaves.Count;

            var repGroupElem = new SchemaElement
            {
                Name = "list",
                RepetitionType = FieldRepetitionType.Repeated,
                NumChildren = 1
            };
            elements.Add(repGroupElem);
            path.Add("list");

            int listRep = nextRep + 1;
            int listDef = nextDef + 1;
            var childNode = BuildWriteNode(elemField, listRep, listDef, FieldRepetitionType.Optional, true, elements, path, leaves, ref isFlat);

            path.RemoveAt(path.Count - 1);
            path.RemoveAt(path.Count - 1);

            return new ParquetSchemaNode
            {
                Kind = ParquetNodeKind.List,
                Name = field.Name,
                Element = outerElem,
                ArrowField = field,
                MaxRepLevel = listRep,
                MaxDefLevel = listDef,
                PresentDefLevel = nextDef,
                RepeatedRepLevel = listRep,
                RepeatedDefLevel = listDef,
                Children = [childNode],
                FirstLeafIndex = firstLeaf,
                LeafCount = leaves.Count - firstLeaf
            };
        }

        if (field.DataType.Id == ArrowTypeId.Map)
        {
            isFlat = false;
            ArrowField entriesField = field.Children.Count > 0 && field.Children[0].Children.Count >= 2
                ? field.Children[0]
                : new ArrowField("entries", ArrowType.Struct, false, [
                    new ArrowField("key", ArrowType.Utf8, false),
                    new ArrowField("value", ArrowType.Utf8, true)
                ]);

            var outerElem = new SchemaElement
            {
                Name = field.Name,
                RepetitionType = repType,
                NumChildren = 1,
                ConvertedType = 1, // MAP
                LogicalType = new ParquetLogicalType { Kind = ParquetLogicalTypeKind.Map }
            };
            elements.Add(outerElem);
            path.Add(field.Name);
            int firstLeaf = leaves.Count;

            var kvGroupElem = new SchemaElement
            {
                Name = "key_value",
                RepetitionType = FieldRepetitionType.Repeated,
                NumChildren = 2
            };
            elements.Add(kvGroupElem);
            path.Add("key_value");

            int mapRep = nextRep + 1;
            int mapDef = nextDef + 1;

            var keyNode = BuildWriteNode(entriesField.Children[0], mapRep, mapDef, FieldRepetitionType.Required, true, elements, path, leaves, ref isFlat);
            var valNode = BuildWriteNode(entriesField.Children[1], mapRep, mapDef, FieldRepetitionType.Optional, true, elements, path, leaves, ref isFlat);

            path.RemoveAt(path.Count - 1);
            path.RemoveAt(path.Count - 1);

            var entriesNode = new ParquetSchemaNode
            {
                Kind = ParquetNodeKind.Struct,
                Name = "key_value",
                Element = kvGroupElem,
                ArrowField = entriesField,
                MaxRepLevel = mapRep,
                MaxDefLevel = mapDef,
                PresentDefLevel = mapDef,
                Children = [keyNode, valNode],
                FirstLeafIndex = firstLeaf,
                LeafCount = leaves.Count - firstLeaf
            };

            return new ParquetSchemaNode
            {
                Kind = ParquetNodeKind.Map,
                Name = field.Name,
                Element = outerElem,
                ArrowField = field,
                MaxRepLevel = mapRep,
                MaxDefLevel = mapDef,
                PresentDefLevel = nextDef,
                RepeatedRepLevel = mapRep,
                RepeatedDefLevel = mapDef,
                Children = [entriesNode],
                FirstLeafIndex = firstLeaf,
                LeafCount = leaves.Count - firstLeaf
            };
        }

        // Leaf
        if (nextDef > 1) isFlat = false;
        SchemaElement leafElem = CreateLeafSchemaElement(field, repType);
        elements.Add(leafElem);
        path.Add(field.Name);

        var leaf = new ParquetSchemaNode
        {
            Kind = ParquetNodeKind.Leaf,
            Name = field.Name,
            Element = leafElem,
            ArrowField = field,
            MaxRepLevel = nextRep,
            MaxDefLevel = nextDef,
            PresentDefLevel = nextDef,
            LeafIndex = leaves.Count,
            PhysicalType = leafElem.Type ?? ParquetType.ByteArray,
            TypeLength = leafElem.TypeLength ?? 0,
            PathInSchema = [.. path],
            FirstLeafIndex = leaves.Count,
            LeafCount = 1
        };
        leaves.Add(leaf);
        path.RemoveAt(path.Count - 1);
        return leaf;
    }

    private static SchemaElement CreateLeafSchemaElement(ArrowField field, FieldRepetitionType repType)
    {
        var elem = new SchemaElement
        {
            Name = field.Name,
            RepetitionType = repType
        };

        switch (field.DataType.Id)
        {
            case ArrowTypeId.Boolean:
                elem.Type = ParquetType.Boolean;
                break;
            case ArrowTypeId.Int8:
                elem.Type = ParquetType.Int32;
                elem.ConvertedType = 15;
                elem.LogicalType = new ParquetLogicalType { Kind = ParquetLogicalTypeKind.Integer, BitWidth = 8, IsSigned = true };
                break;
            case ArrowTypeId.UInt8:
                elem.Type = ParquetType.Int32;
                elem.ConvertedType = 11;
                elem.LogicalType = new ParquetLogicalType { Kind = ParquetLogicalTypeKind.Integer, BitWidth = 8, IsSigned = false };
                break;
            case ArrowTypeId.Int16:
                elem.Type = ParquetType.Int32;
                elem.ConvertedType = 16;
                elem.LogicalType = new ParquetLogicalType { Kind = ParquetLogicalTypeKind.Integer, BitWidth = 16, IsSigned = true };
                break;
            case ArrowTypeId.UInt16:
                elem.Type = ParquetType.Int32;
                elem.ConvertedType = 12;
                elem.LogicalType = new ParquetLogicalType { Kind = ParquetLogicalTypeKind.Integer, BitWidth = 16, IsSigned = false };
                break;
            case ArrowTypeId.Int32:
                elem.Type = ParquetType.Int32;
                break;
            case ArrowTypeId.UInt32:
                elem.Type = ParquetType.Int32;
                elem.ConvertedType = 13;
                elem.LogicalType = new ParquetLogicalType { Kind = ParquetLogicalTypeKind.Integer, BitWidth = 32, IsSigned = false };
                break;
            case ArrowTypeId.Date32:
                elem.Type = ParquetType.Int32;
                elem.ConvertedType = 6;
                elem.LogicalType = new ParquetLogicalType { Kind = ParquetLogicalTypeKind.Date };
                break;
            case ArrowTypeId.Int64:
                elem.Type = ParquetType.Int64;
                break;
            case ArrowTypeId.UInt64:
                elem.Type = ParquetType.Int64;
                elem.ConvertedType = 14;
                elem.LogicalType = new ParquetLogicalType { Kind = ParquetLogicalTypeKind.Integer, BitWidth = 64, IsSigned = false };
                break;
            case ArrowTypeId.Date64:
            case ArrowTypeId.Timestamp:
                elem.Type = ParquetType.Int64;
                elem.ConvertedType = 10;
                elem.LogicalType = new ParquetLogicalType { Kind = ParquetLogicalTypeKind.Timestamp, IsAdjustedToUtc = true, TimeUnit = ParquetTimeUnit.Micros };
                break;
            case ArrowTypeId.Time64:
                elem.Type = ParquetType.Int64;
                elem.ConvertedType = 8;
                elem.LogicalType = new ParquetLogicalType { Kind = ParquetLogicalTypeKind.Time, IsAdjustedToUtc = false, TimeUnit = ParquetTimeUnit.Micros };
                break;
            case ArrowTypeId.Duration:
                elem.Type = ParquetType.Int64;
                break;
            case ArrowTypeId.Float:
                elem.Type = ParquetType.Float;
                break;
            case ArrowTypeId.Double:
                elem.Type = ParquetType.Double;
                break;
            case ArrowTypeId.Float16:
                elem.Type = ParquetType.FixedLenByteArray;
                elem.TypeLength = 2;
                elem.LogicalType = new ParquetLogicalType { Kind = ParquetLogicalTypeKind.Float16 };
                break;
            case ArrowTypeId.Decimal128:
                elem.Type = ParquetType.FixedLenByteArray;
                elem.TypeLength = 16;
                elem.Precision = field.DecimalPrecision > 0 ? field.DecimalPrecision : 38;
                elem.Scale = field.DecimalScale;
                elem.ConvertedType = 5;
                elem.LogicalType = new ParquetLogicalType { Kind = ParquetLogicalTypeKind.Decimal, Precision = elem.Precision.Value, Scale = elem.Scale.Value };
                break;
            case ArrowTypeId.FixedSizeBinary:
                elem.Type = ParquetType.FixedLenByteArray;
                elem.TypeLength = field.FixedByteWidth > 0 ? field.FixedByteWidth : 16;
                break;
            case ArrowTypeId.Utf8:
            case ArrowTypeId.LargeUtf8:
                elem.Type = ParquetType.ByteArray;
                elem.ConvertedType = 0; // UTF8
                break;
            case ArrowTypeId.Binary:
            case ArrowTypeId.LargeBinary:
                elem.Type = ParquetType.ByteArray;
                break;
            default:
                elem.Type = ParquetType.ByteArray;
                break;
        }

        return elem;
    }

    private static ArrowField MapLeafField(SchemaElement elem, bool isNullable)
    {
        if (elem.LogicalType != null)
        {
            var lt = elem.LogicalType;
            switch (lt.Kind)
            {
                case ParquetLogicalTypeKind.String:
                case ParquetLogicalTypeKind.Enum:
                case ParquetLogicalTypeKind.Json:
                    return new ArrowField(elem.Name, ArrowType.Utf8, isNullable);
                case ParquetLogicalTypeKind.Bson:
                    return new ArrowField(elem.Name, ArrowType.Binary, isNullable);
                case ParquetLogicalTypeKind.Date:
                    return new ArrowField(elem.Name, ArrowType.Date32, isNullable);
                case ParquetLogicalTypeKind.Time:
                    return new ArrowField(elem.Name, ArrowType.Time64, isNullable);
                case ParquetLogicalTypeKind.Timestamp:
                    return new ArrowField(elem.Name, ArrowType.Timestamp, isNullable);
                case ParquetLogicalTypeKind.Decimal:
                    return ArrowField.Decimal(elem.Name, lt.Precision, lt.Scale, isNullable);
                case ParquetLogicalTypeKind.Float16:
                    return new ArrowField(elem.Name, ArrowType.Float16, isNullable);
                case ParquetLogicalTypeKind.Uuid:
                    return ArrowField.FixedSizeBinary(elem.Name, 16, isNullable);
                case ParquetLogicalTypeKind.Integer:
                    return new ArrowField(elem.Name, (lt.BitWidth, lt.IsSigned) switch
                    {
                        (8, true) => ArrowType.Int8,
                        (8, false) => ArrowType.UInt8,
                        (16, true) => ArrowType.Int16,
                        (16, false) => ArrowType.UInt16,
                        (32, false) => ArrowType.UInt32,
                        (64, true) => ArrowType.Int64,
                        (64, false) => ArrowType.UInt64,
                        _ => ArrowType.Int32
                    }, isNullable);
            }
        }

        if (elem.ConvertedType.HasValue)
        {
            switch (elem.ConvertedType.Value)
            {
                case 0: // UTF8
                case 4: // ENUM
                case 19: // JSON
                    return new ArrowField(elem.Name, ArrowType.Utf8, isNullable);
                case 20: // BSON
                    return new ArrowField(elem.Name, ArrowType.Binary, isNullable);
                case 5: // DECIMAL
                    return ArrowField.Decimal(elem.Name, elem.Precision ?? 38, elem.Scale ?? 0, isNullable);
                case 6: // DATE
                    return new ArrowField(elem.Name, ArrowType.Date32, isNullable);
                case 7:
                case 8:
                    return new ArrowField(elem.Name, ArrowType.Time64, isNullable);
                case 9:
                case 10:
                    return new ArrowField(elem.Name, ArrowType.Timestamp, isNullable);
                case 11: return new ArrowField(elem.Name, ArrowType.UInt8, isNullable);
                case 12: return new ArrowField(elem.Name, ArrowType.UInt16, isNullable);
                case 13: return new ArrowField(elem.Name, ArrowType.UInt32, isNullable);
                case 14: return new ArrowField(elem.Name, ArrowType.UInt64, isNullable);
                case 15: return new ArrowField(elem.Name, ArrowType.Int8, isNullable);
                case 16: return new ArrowField(elem.Name, ArrowType.Int16, isNullable);
                case 17: return new ArrowField(elem.Name, ArrowType.Int32, isNullable);
                case 18: return new ArrowField(elem.Name, ArrowType.Int64, isNullable);
            }
        }

        return (elem.Type ?? ParquetType.ByteArray) switch
        {
            ParquetType.Boolean => new ArrowField(elem.Name, ArrowType.Boolean, isNullable),
            ParquetType.Int32 => new ArrowField(elem.Name, ArrowType.Int32, isNullable),
            ParquetType.Int64 => new ArrowField(elem.Name, ArrowType.Int64, isNullable),
            ParquetType.Float => new ArrowField(elem.Name, ArrowType.Float, isNullable),
            ParquetType.Double => new ArrowField(elem.Name, ArrowType.Double, isNullable),
            ParquetType.FixedLenByteArray => ArrowField.FixedSizeBinary(elem.Name, Math.Max(elem.TypeLength ?? 16, 1), isNullable),
            ParquetType.Int96 => ArrowField.FixedSizeBinary(elem.Name, 12, isNullable),
            _ => new ArrowField(elem.Name, ArrowType.Utf8, isNullable)
        };
    }
}
