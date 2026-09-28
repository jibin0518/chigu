using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using ACadSharp;
using ACadSharp.Entities;
using ACadSharp.IO;
using ACadSharp.Objects;
using ACadSharp.Tables;
using ACadSharp.XData;
using CSMath;

namespace DwgAutoResize;

/// <summary>
/// 수정 알고리즘이 끝난 작업 문서에서 출력에 필요한 정보만 캡처한다.
/// 원본 Handle은 오류 메시지와 객체 대응 추적에만 사용한다.
/// </summary>
internal sealed class DrawingSnapshot
{
    public ACadVersion Version { get; }
    public string CodePage { get; }
    public CadDocument StyleSource { get; }
    public IReadOnlyList<DrawingEntitySnapshot> ModelEntities { get; }

    private DrawingSnapshot(
        ACadVersion version,
        string codePage,
        CadDocument styleSource,
        IReadOnlyList<DrawingEntitySnapshot> modelEntities
    )
    {
        Version = version;
        CodePage = codePage;
        StyleSource = styleSource;
        ModelEntities = modelEntities;
    }

    public static DrawingSnapshot Capture(CadDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        List<DrawingEntitySnapshot> entities = document.Entities
            .Select(entity => new DrawingEntitySnapshot(
                entity.Handle,
                entity.ObjectName,
                entity
            ))
            .ToList();

        return new DrawingSnapshot(
            document.Header.Version,
            document.Header.CodePage,
            document,
            entities
        );
    }
}

internal sealed record DrawingEntitySnapshot(
    ulong SourceHandle,
    string DxfName,
    Entity SourceEntity
);

/// <summary>
/// 새 DWG에 생성할 최종 객체 목록이다. 원본 객체를 변경하지 않으며,
/// Handle/Owner는 계획에 포함하지 않는다.
/// </summary>
internal sealed class DrawingPlan
{
    public DrawingSnapshot Snapshot { get; }
    public IReadOnlyList<DrawingEntityPlan> ModelEntities { get; }

    private DrawingPlan(
        DrawingSnapshot snapshot,
        IReadOnlyList<DrawingEntityPlan> modelEntities
    )
    {
        Snapshot = snapshot;
        ModelEntities = modelEntities;
    }

    public static DrawingPlan Create(DrawingSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        List<DrawingEntityPlan> entities = new();
        List<string> unsupported = new();

        foreach (DrawingEntitySnapshot item in snapshot.ModelEntities)
        {
            if (!DwgDocumentBuilder.IsSupportedEntity(item.SourceEntity))
            {
                unsupported.Add(
                    $"{item.DxfName}(Handle={item.SourceHandle:X})"
                );
                continue;
            }

            if (item.SourceEntity is Insert insert &&
                insert.Attributes.Count > 0)
            {
                unsupported.Add(
                    $"INSERT 속성 포함(Handle={item.SourceHandle:X})"
                );
                continue;
            }

            entities.Add(new DrawingEntityPlan(
                item.SourceHandle,
                item.SourceEntity,
                item.SourceEntity.Layer.Name,
                item.SourceEntity.LineType.Name,
                item.SourceEntity is TextEntity text
                    ? text.Style.Name
                    : item.SourceEntity is MText mtext
                        ? mtext.Style.Name
                        : null,
                item.SourceEntity is Dimension dimension
                    ? dimension.Style.Name
                    : null,
                item.SourceEntity is Insert blockReference
                    ? blockReference.Block?.Name
                    : null
            ));
        }

        if (unsupported.Count > 0)
        {
            throw new NotSupportedException(
                "새 DWG 재구성에서 아직 지원하지 않는 객체가 있습니다. " +
                "객체를 삭제한 채 저장하지 않고 작업을 중단합니다.\n" +
                string.Join("\n", unsupported)
            );
        }

        return new DrawingPlan(snapshot, entities);
    }
}

internal sealed record DrawingEntityPlan(
    ulong SourceHandle,
    Entity SourceEntity,
    string LayerName,
    string LineTypeName,
    string? TextStyleName,
    string? DimensionStyleName,
    string? InsertBlockName
);

internal enum DwgBuildContent
{
    GeometryOnly,
    GeometryAndText,
    Full
}

/// <summary>
/// DrawingPlan으로부터 Handle과 Owner가 없는 새 객체를 생성하고 새 문서에
/// 등록한다. Model Space 엔티티에는 CadObject.Clone()을 사용하지 않는다.
/// </summary>
internal sealed class DwgDocumentBuilder
{
    private static readonly HashSet<string> ExcludedScalarProperties = new(
        StringComparer.Ordinal
    )
    {
        "Attributes",
        "Block",
        "BookColor",
        "Document",
        "ExtendedData",
        "Handle",
        "Layer",
        "LineType",
        "Material",
        "Name",
        "ObjectName",
        "ObjectType",
        "Owner",
        "ProxyGeometries",
        "Reactors",
        "Style",
        "SubclassMarker",
        "XDictionary"
    };

    public CadDocument Build(
        DrawingPlan plan,
        DwgBuildContent content = DwgBuildContent.Full
    )
    {
        ArgumentNullException.ThrowIfNull(plan);

        CadDocument target = new(plan.Snapshot.Version)
        {
            Header =
            {
                CodePage = plan.Snapshot.CodePage,
                ShowModelSpace = true
            }
        };

        RemoveIncompatiblePost2000Defaults(target);
        CopySourceStyles(plan.Snapshot.StyleSource, target);
        NormalizeUsedDimensionTextHeights(plan, target);

        Dictionary<string, BlockRecord> insertBlocks =
            BuildReferencedBlocks(plan, target);

        foreach (DrawingEntityPlan entityPlan in plan.ModelEntities)
        {
            if (!ShouldInclude(entityPlan.SourceEntity, content))
            {
                continue;
            }

            Entity entity = CreateEntity(entityPlan, insertBlocks);
            ResolveEntityReferences(entity, entityPlan, target);
            target.Entities.Add(entity);

            if (entity is Dimension dimension)
            {
                bool textWasUserPositioned =
                    dimension.IsTextUserDefinedLocation;
                XYZ plannedTextPoint = dimension.TextMiddlePoint;

                // ACadSharp UpdateBlock()은 사용자 지정 위치가 아니면 기존
                // TextMiddlePoint를 다시 계산한다. 원본 표시 위치를 유지하도록
                // 생성 중에만 고정하고 원래 플래그를 되돌린다.
                dimension.IsTextUserDefinedLocation = true;
                dimension.UpdateBlock();
                dimension.TextMiddlePoint = plannedTextPoint;
                dimension.IsTextUserDefinedLocation =
                    textWasUserPositioned;
                NormalizeDimensionBlock(dimension);
            }
        }

        NormalizeDimensionBlockNames(target);
        NormalizeAllVisibility(target);
        UpdateDisplayBounds(target);
        target.DictionaryVariables?.AddOrUpdateVariable("DIMASSOC", "1");
        RemoveGeneratedPaperViewports(target);
        target.UpdateDxfClasses(true);

        return target;
    }

    /// <summary>
    /// 원본 도면에서 일부 두께/높이 치수만 다른 DIMSTYLE을 사용해
    /// 글자 높이가 작더라도, 출력 DWG에서는 실제 사용 빈도가 가장 높은
    /// 치수 글자 높이로 통일한다. 스타일의 선, 화살표, 단위 형식 등은
    /// 그대로 두고 TextHeight만 맞춘다.
    /// </summary>
    private static void NormalizeUsedDimensionTextHeights(
        DrawingPlan plan,
        CadDocument target
    )
    {
        var usedDimensions = plan.ModelEntities
            .Where(item => item.SourceEntity is Dimension)
            .Select(item => new
            {
                item.DimensionStyleName,
                TextHeight = ((Dimension)item.SourceEntity).Style.TextHeight
            })
            .Where(item =>
                !string.IsNullOrWhiteSpace(item.DimensionStyleName) &&
                double.IsFinite(item.TextHeight) &&
                item.TextHeight > 0.0)
            .ToList();

        if (usedDimensions.Count == 0)
        {
            return;
        }

        double commonTextHeight = usedDimensions
            .GroupBy(item => Math.Round(
                item.TextHeight,
                6,
                MidpointRounding.AwayFromZero
            ))
            .OrderByDescending(group => group.Count())
            .ThenByDescending(group => group.Key)
            .First()
            .Key;

        foreach (string styleName in usedDimensions
            .Select(item => item.DimensionStyleName!)
            .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (target.DimensionStyles.TryGetValue(
                    styleName,
                    out DimensionStyle targetStyle))
            {
                targetStyle.TextHeight = commonTextHeight;
            }
        }
    }

    public void Save(DrawingPlan plan, string outputPath)
    {
        CadDocument document = Build(plan);

        // 후속 처리에서 기본 Viewport가 다시 생긴 경우도 저장 직전에 제거한다.
        RemoveGeneratedPaperViewports(document);

        using DwgWriter writer = new(outputPath, document);
        writer.Write();
    }

    internal static bool IsSupportedEntity(Entity entity)
    {
        return entity is Line or
            Arc or
            Circle or
            LwPolyline or
            Polyline2D or
            TextEntity or
            MText or
            DimensionAligned or
            Insert;
    }

    private static bool ShouldInclude(
        Entity entity,
        DwgBuildContent content
    )
    {
        return content switch
        {
            DwgBuildContent.GeometryOnly =>
                entity is not TextEntity &&
                entity is not MText &&
                entity is not Dimension,
            DwgBuildContent.GeometryAndText => entity is not Dimension,
            _ => true
        };
    }

    private static Entity CreateEntity(
        DrawingEntityPlan plan,
        IReadOnlyDictionary<string, BlockRecord> insertBlocks
    )
    {
        Entity source = plan.SourceEntity;
        Entity target;

        if (source is Insert)
        {
            if (plan.InsertBlockName == null ||
                !insertBlocks.TryGetValue(
                    plan.InsertBlockName,
                    out BlockRecord? targetBlock
                ))
            {
                throw new InvalidDataException(
                    $"INSERT 블록을 재구성하지 못했습니다. " +
                    $"Handle={plan.SourceHandle:X}, " +
                    $"Block={plan.InsertBlockName ?? "(없음)"}"
                );
            }

            target = new Insert(targetBlock);
        }
        else
        {
            target = Activator.CreateInstance(source.GetType()) as Entity
                ?? throw new NotSupportedException(
                    $"새 {source.GetType().Name} 객체를 생성할 수 없습니다. " +
                    $"Handle={plan.SourceHandle:X}"
                );
        }

        CopyWritableScalarProperties(source, target);
        CopyPolylineVertices(source, target);
        CopyExtendedData(source, target);
        target.IsInvisible = false;

        return target;
    }

    private static void CopyPolylineVertices(
        Entity source,
        Entity target
    )
    {
        if (source is LwPolyline sourceLw &&
            target is LwPolyline targetLw)
        {
            foreach (LwPolyline.Vertex vertex in sourceLw.Vertices)
            {
                targetLw.Vertices.Add(new LwPolyline.Vertex(
                    new XY(vertex.Location.X, vertex.Location.Y)
                )
                {
                    Bulge = vertex.Bulge,
                    CurveTangent = vertex.CurveTangent,
                    EndWidth = vertex.EndWidth,
                    Flags = vertex.Flags,
                    Id = vertex.Id,
                    StartWidth = vertex.StartWidth
                });
            }
        }
        else if (source is Polyline2D source2d &&
            target is Polyline2D target2d)
        {
            foreach (Vertex2D vertex in source2d.Vertices)
            {
                target2d.Vertices.Add(new Vertex2D(new XYZ(
                    vertex.Location.X,
                    vertex.Location.Y,
                    vertex.Location.Z
                ))
                {
                    Bulge = vertex.Bulge,
                    CurveTangent = vertex.CurveTangent,
                    EndWidth = vertex.EndWidth,
                    Flags = vertex.Flags,
                    Id = vertex.Id,
                    StartWidth = vertex.StartWidth
                });
            }
        }
    }

    private static void CopyExtendedData(
        CadObject source,
        CadObject target
    )
    {
        foreach (KeyValuePair<AppId, ExtendedData> item in
            source.ExtendedData)
        {
            if (item.Value.Records.Any(record =>
                record is IExtendedDataHandleReference))
            {
                throw new NotSupportedException(
                    $"{source.ObjectName} Handle={source.Handle:X}의 XData에 " +
                    "원본 객체 Handle 참조가 있습니다. 잘못된 참조를 새 " +
                    "DWG에 기록하지 않도록 저장을 중단합니다."
                );
            }

            // XData record는 Owner를 갖지 않는 값 객체다. 새 AppId 이름으로
            // 등록해 원본 AppId Handle/Owner는 가져오지 않는다.
            target.ExtendedData.Add(
                item.Key.Name,
                new ExtendedData(item.Value.Records)
            );
        }
    }

    private static void CopyWritableScalarProperties(
        object source,
        object target
    )
    {
        Type sourceType = source.GetType();

        foreach (PropertyInfo sourceProperty in
            sourceType.GetProperties(BindingFlags.Instance | BindingFlags.Public))
        {
            if (!sourceProperty.CanRead ||
                sourceProperty.GetIndexParameters().Length > 0 ||
                ExcludedScalarProperties.Contains(sourceProperty.Name))
            {
                continue;
            }

            if (sourceProperty.SetMethod?.IsPublic != true ||
                !sourceProperty.DeclaringType!.IsInstanceOfType(target))
            {
                continue;
            }

            Type propertyType = sourceProperty.PropertyType;
            if (!propertyType.IsValueType && propertyType != typeof(string))
            {
                continue;
            }

            try
            {
                sourceProperty.SetValue(
                    target,
                    sourceProperty.GetValue(source)
                );
            }
            catch (Exception exception)
            {
                throw new InvalidDataException(
                    $"{sourceType.Name}.{sourceProperty.Name} 속성을 " +
                    "새 객체에 복사하지 못했습니다.",
                    exception
                );
            }
        }
    }

    private static void ResolveEntityReferences(
        Entity target,
        DrawingEntityPlan plan,
        CadDocument document
    )
    {
        target.Layer = document.Layers[plan.LayerName];
        target.LineType = document.LineTypes[plan.LineTypeName];

        if (target is TextEntity text && plan.TextStyleName != null)
        {
            text.Style = document.TextStyles[plan.TextStyleName];
        }
        else if (target is MText mtext && plan.TextStyleName != null)
        {
            mtext.Style = document.TextStyles[plan.TextStyleName];
        }

        if (target is Dimension dimension &&
            plan.DimensionStyleName != null)
        {
            dimension.Style =
                document.DimensionStyles[plan.DimensionStyleName];
        }
    }

    private static Dictionary<string, BlockRecord> BuildReferencedBlocks(
        DrawingPlan plan,
        CadDocument target
    )
    {
        Dictionary<string, BlockRecord> result = new(
            StringComparer.OrdinalIgnoreCase
        );

        Queue<BlockRecord> pending = new(
            plan.ModelEntities
                .Select(item => item.SourceEntity)
                .OfType<Insert>()
                .Select(insert => insert.Block)
                .Where(block => block != null)
        );

        HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase);

        while (pending.Count > 0)
        {
            BlockRecord sourceBlock = pending.Dequeue();
            if (!visited.Add(sourceBlock.Name))
            {
                continue;
            }

            if (sourceBlock.Entities.Any(entity =>
                !IsSupportedEntity(entity) ||
                entity is Dimension ||
                entity is Insert { Attributes.Count: > 0 }))
            {
                throw new NotSupportedException(
                    $"블록 '{sourceBlock.Name}' 안에 아직 재구성할 수 없는 " +
                    "객체가 있습니다. 객체 누락을 막기 위해 저장을 중단합니다."
                );
            }

            BlockRecord targetBlock = new(sourceBlock.Name)
            {
                CanScale = sourceBlock.CanScale,
                Units = sourceBlock.Units
            };
            target.BlockRecords.Add(targetBlock);
            result.Add(sourceBlock.Name, targetBlock);

            foreach (Insert nested in sourceBlock.Entities.OfType<Insert>())
            {
                pending.Enqueue(nested.Block);
            }
        }

        // 모든 BlockRecord를 먼저 등록한 뒤 내부 객체를 채운다.
        foreach (string name in visited)
        {
            BlockRecord sourceBlock =
                plan.Snapshot.StyleSource.BlockRecords[name];
            BlockRecord targetBlock = result[name];

            foreach (Entity sourceEntity in sourceBlock.Entities)
            {
                DrawingEntityPlan nestedPlan = new(
                    sourceEntity.Handle,
                    sourceEntity,
                    sourceEntity.Layer.Name,
                    sourceEntity.LineType.Name,
                    sourceEntity is TextEntity text
                        ? text.Style.Name
                        : sourceEntity is MText mtext
                            ? mtext.Style.Name
                            : null,
                    null,
                    sourceEntity is Insert insert
                        ? insert.Block.Name
                        : null
                );

                Entity targetEntity = CreateEntity(nestedPlan, result);
                ResolveEntityReferences(targetEntity, nestedPlan, target);
                targetBlock.Entities.Add(targetEntity);
            }
        }

        return result;
    }

    private static void CopySourceStyles(
        CadDocument source,
        CadDocument target
    )
    {
        foreach (LineType sourceItem in source.LineTypes)
        {
            if (target.LineTypes.TryGetValue(
                sourceItem.Name,
                out LineType existing
            ))
            {
                CopyTableEntryScalars(sourceItem, existing);
            }
            else
            {
                LineType copy = (LineType)sourceItem.Clone();
                StripExtendedDictionary(copy);
                target.LineTypes.Add(copy);
            }
        }

        foreach (Layer sourceItem in source.Layers)
        {
            Layer targetItem;
            if (target.Layers.TryGetValue(sourceItem.Name, out Layer existing))
            {
                targetItem = existing;
                CopyTableEntryScalars(sourceItem, targetItem);
            }
            else
            {
                targetItem = (Layer)sourceItem.Clone();
                StripExtendedDictionary(targetItem);
                target.Layers.Add(targetItem);
            }

            if (target.LineTypes.TryGetValue(
                sourceItem.LineType.Name,
                out LineType layerLineType
            ))
            {
                targetItem.LineType = layerLineType;
            }
        }

        foreach (TextStyle sourceItem in source.TextStyles)
        {
            if (target.TextStyles.TryGetValue(
                sourceItem.Name,
                out TextStyle existing
            ))
            {
                CopyTableEntryScalars(sourceItem, existing);
            }
            else
            {
                TextStyle copy = (TextStyle)sourceItem.Clone();
                StripExtendedDictionary(copy);
                target.TextStyles.Add(copy);
            }
        }

        foreach (DimensionStyle sourceItem in source.DimensionStyles)
        {
            DimensionStyle targetItem;
            if (target.DimensionStyles.TryGetValue(
                sourceItem.Name,
                out DimensionStyle existing
            ))
            {
                targetItem = existing;
                CopyTableEntryScalars(sourceItem, targetItem);
            }
            else
            {
                targetItem = (DimensionStyle)sourceItem.Clone();
                StripExtendedDictionary(targetItem);
                target.DimensionStyles.Add(targetItem);
            }

            if (sourceItem.Style != null &&
                target.TextStyles.TryGetValue(
                    sourceItem.Style.Name,
                    out TextStyle textStyle
                ))
            {
                targetItem.Style = textStyle;
            }

            targetItem.LineType = ResolveLineType(sourceItem.LineType, target);
            targetItem.LineTypeExt1 = ResolveLineType(
                sourceItem.LineTypeExt1,
                target
            );
            targetItem.LineTypeExt2 = ResolveLineType(
                sourceItem.LineTypeExt2,
                target
            );
            targetItem.LeaderArrow = ResolveArrowBlock(
                sourceItem.LeaderArrow,
                target
            );
            targetItem.ArrowBlock = ResolveArrowBlock(
                sourceItem.ArrowBlock,
                target
            );
            targetItem.DimArrow1 = ResolveArrowBlock(
                sourceItem.DimArrow1,
                target
            );
            targetItem.DimArrow2 = ResolveArrowBlock(
                sourceItem.DimArrow2,
                target
            );
        }
    }

    private static LineType? ResolveLineType(
        LineType? source,
        CadDocument target
    )
    {
        return source != null && target.LineTypes.TryGetValue(
            source.Name,
            out LineType result
        )
            ? result
            : null;
    }

    private static BlockRecord? ResolveArrowBlock(
        BlockRecord? source,
        CadDocument target
    )
    {
        if (source == null)
        {
            return null;
        }

        if (target.BlockRecords.TryGetValue(
            source.Name,
            out BlockRecord existing
        ))
        {
            return existing;
        }

        BlockRecord copy = (BlockRecord)source.Clone();
        StripExtendedDictionary(copy);
        foreach (Entity entity in copy.Entities)
        {
            StripExtendedDictionary(entity);
        }

        target.BlockRecords.Add(copy);
        return copy;
    }

    private static void StripExtendedDictionary(CadObject item)
    {
        FieldInfo? field = typeof(CadObject).GetField(
            "_xdictionary",
            BindingFlags.Instance | BindingFlags.NonPublic
        );
        field?.SetValue(item, null);
    }

    private static void CopyTableEntryScalars(
        TableEntry source,
        TableEntry target
    )
    {
        CopyWritableScalarProperties(source, target);
    }

    private static void NormalizeDimensionBlock(Dimension dimension)
    {
        if (dimension.Block == null)
        {
            throw new InvalidDataException(
                "치수 그래픽 블록이 생성되지 않았습니다."
            );
        }

        dimension.Block.IsAnonymous = true;
        dimension.Block.BlockEntity.IsInvisible = false;
        dimension.Block.BlockEnd.IsInvisible = false;

        foreach (Entity child in dimension.Block.Entities)
        {
            child.IsInvisible = false;
            if (child is MText text &&
                text.LineSpacingStyle == LineSpacingStyleType.None)
            {
                text.LineSpacingStyle = LineSpacingStyleType.AtLeast;
            }
        }
    }

    private static void NormalizeDimensionBlockNames(CadDocument document)
    {
        List<BlockRecord> blocks = document.Entities
            .OfType<Dimension>()
            .Select(dimension => dimension.Block)
            .OfType<BlockRecord>()
            .Distinct()
            .ToList();

        for (int index = 0; index < blocks.Count; index++)
        {
            blocks[index].Name = $"*D_TMP_{index}";
        }

        for (int index = 0; index < blocks.Count; index++)
        {
            blocks[index].Name = $"*D{index}";
            blocks[index].IsAnonymous = true;
        }
    }

    private static void NormalizeAllVisibility(CadDocument document)
    {
        foreach (BlockRecord block in document.BlockRecords)
        {
            block.BlockEntity.IsInvisible = false;
            block.BlockEnd.IsInvisible = false;

            foreach (Entity entity in block.Entities)
            {
                entity.IsInvisible = false;
            }
        }
    }

    private static void UpdateDisplayBounds(CadDocument document)
    {
        List<Entity> focusEntities = document.Entities
            .Where(entity =>
                string.Equals(
                    entity.Layer?.Name,
                    "치수",
                    StringComparison.OrdinalIgnoreCase
                ) ||
                string.Equals(
                    entity.Layer?.Name,
                    "치구",
                    StringComparison.OrdinalIgnoreCase
                ))
            .ToList();

        // 지정 레이어가 없는 예외적인 도면은 화면 정보가 비지 않도록
        // 기존처럼 Model Space 전체 객체를 사용한다.
        IEnumerable<Entity> boundsEntities = focusEntities.Count > 0
            ? focusEntities
            : document.Entities;

        bool hasBounds = false;
        XYZ min = XYZ.Zero;
        XYZ max = XYZ.Zero;

        foreach (Entity entity in boundsEntities)
        {
            try
            {
                var bounds = entity.GetBoundingBox();
                if (!double.IsFinite(bounds.Min.X) ||
                    !double.IsFinite(bounds.Min.Y) ||
                    !double.IsFinite(bounds.Min.Z) ||
                    !double.IsFinite(bounds.Max.X) ||
                    !double.IsFinite(bounds.Max.Y) ||
                    !double.IsFinite(bounds.Max.Z))
                {
                    continue;
                }

                if (!hasBounds)
                {
                    min = bounds.Min;
                    max = bounds.Max;
                    hasBounds = true;
                }
                else
                {
                    min = new XYZ(
                        Math.Min(min.X, bounds.Min.X),
                        Math.Min(min.Y, bounds.Min.Y),
                        Math.Min(min.Z, bounds.Min.Z)
                    );
                    max = new XYZ(
                        Math.Max(max.X, bounds.Max.X),
                        Math.Max(max.Y, bounds.Max.Y),
                        Math.Max(max.Z, bounds.Max.Z)
                    );
                }
            }
            catch
            {
                // 범위를 제공하지 않는 객체는 제외하고 나머지로 계산한다.
            }
        }

        if (!hasBounds)
        {
            return;
        }

        document.Header.ModelSpaceExtMin = min;
        document.Header.ModelSpaceExtMax = max;

        if (document.VPorts.TryGetValue(
            VPort.DefaultName,
            out VPort active
        ))
        {
            double width = Math.Max(max.X - min.X, 1.0);
            double height = Math.Max(max.Y - min.Y, 1.0);
            active.Center = new XY(
                (min.X + max.X) / 2.0,
                (min.Y + max.Y) / 2.0
            );
            active.ViewHeight = height * 1.10;
            active.AspectRatio = width / height;
            active.ShowGrid = false;
        }
    }

    private static void RemoveIncompatiblePost2000Defaults(
        CadDocument document
    )
    {
        if (document.Header.Version != ACadVersion.AC1015)
        {
            return;
        }

        // ACadSharp가 AC1015 새 문서에도 만드는 최신 객체들이다.
        // Aspire 9 계열에서 CTABLESTYLE/Proxy 경고를 만들었던 객체만
        // 버전 조건을 걸어 제거하며 일반 Dictionary는 유지한다.
        document.DictionaryVariables?.Remove(
            DictionaryVariable.CurrentTableStyle
        );
        document.DictionaryVariables?.Remove(
            DictionaryVariable.CurrentAnnotationScale
        );
        document.DictionaryVariables?.Remove(
            DictionaryVariable.CurrentMultiLeaderStyle
        );
        document.DictionaryVariables?.Remove("CVIEWDETAILSTYLE");
        document.DictionaryVariables?.Remove("CVIEWSECTIONSTYLE");

        document.TableStyles?.Clear();
        document.Materials?.Clear();
        document.Scales?.Clear();
        document.MLeaderStyles?.Clear();

        document.RootDictionary?.Remove(CadDictionary.AcadTableStyle);
        document.RootDictionary?.Remove(CadDictionary.AcadMaterial);
        document.RootDictionary?.Remove(CadDictionary.AcadScaleList);
        document.RootDictionary?.Remove(CadDictionary.AcadMLeaderStyle);
    }

    private static void RemoveGeneratedPaperViewports(
        CadDocument document
    )
    {
        foreach (BlockRecord block in document.BlockRecords.ToList())
        {
            List<Viewport> generated = block.Entities
                .OfType<Viewport>()
                .Where(viewport => viewport.RepresentsPaper)
                .ToList();

            if (generated.Count == 0)
            {
                continue;
            }

            // ACadSharp는 첫 Paper Viewport 삭제를 이벤트에서 취소한다.
            // 새 출력 문서에 자동 생성된 Viewport만 대상으로 Layout 연결을
            // 잠시 해제해 정상 Collection API로 제거한다.
            FieldInfo? layoutField = typeof(BlockRecord).GetField(
                "_layout",
                BindingFlags.Instance | BindingFlags.NonPublic
            );
            object? savedLayout = layoutField?.GetValue(block);

            try
            {
                layoutField?.SetValue(block, null);
                foreach (Viewport viewport in generated)
                {
                    block.Entities.Remove(viewport);
                }
            }
            finally
            {
                layoutField?.SetValue(block, savedLayout);
            }

            if (savedLayout != null)
            {
                FieldInfo? lastViewportField = savedLayout.GetType().GetField(
                    "_lastViewport",
                    BindingFlags.Instance | BindingFlags.NonPublic
                );
                lastViewportField?.SetValue(savedLayout, null);
            }
        }
    }
}
