using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using ACadSharp;
using ACadSharp.Entities;
using ACadSharp.IO;
using ACadSharp.Objects;
using ACadSharp.Tables;
using CSMath;

namespace DwgAutoResize;

/// <summary>
/// DWG 자동 수정 프로그램 버전 2의 초기 기반 코드.
///
/// 현재 포함된 기능:
/// 1. DWG 파일 선택 UI
/// 2. DWG 파일 읽기
/// 3. 모든 Model Space 객체의 종류, 레이어, Handle, 좌표 및 크기 수집
/// 4. 객체 정보 TXT 보고서 저장
/// 5. DWG 저장 전 기본 객체 검증
/// 6. 수정된 문서를 새 DWG로 저장하는 공통 함수
///
/// 패널 탐색, 크기 변경, 볼트 구멍 처리, 치수 처리 및 재배치는
/// 버전 2 규칙에 맞춰 이후 새로 추가한다.
/// </summary>
internal static class Program_V2
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();

        ResizeMainForm mainForm = new()
        {
            AnalyzeDwgFile = AnalyzeDwgFileForUi,
            ConvertDwgFile = ConvertDwgFileFromUi
        };

        Application.Run(mainForm);
    }

    /// <summary>
    /// UI 파일 목록에 표시할 현재 치수만 읽는다.
    /// 이 단계에서는 도면을 수정하거나 새 DWG를 저장하지 않는다.
    /// </summary>
    private static DwgFileSizeSnapshot AnalyzeDwgFileForUi(
        string dwgPath
    )
    {
        var context = LoadDwgProcessingContext(
            dwgPath,
            false
        );

        return new DwgFileSizeSnapshot
        {
            FilePath = dwgPath,
            Width = context.CurrentValues.Width,
            Height = context.CurrentValues.Height,
            Thickness = context.CurrentValues.Thickness,
            LayoutSizes = ReadRecognizedPanelSizes(
                context.PanelGroups,
                context.NestedVertex16Bindings
            )
        };
    }

    /// <summary>
    /// 기존 패널 탐색 결과를 조립 묶음별로 나누어 고급 설정에 표시할 크기를 읽는다.
    /// 일반 패널과 연결된 두께 패널 및 내부 16꼭짓점 패널을 같은 치구로 취급한다.
    /// </summary>
    private static List<DwgLayoutSizeSnapshot> ReadRecognizedPanelSizes(
        IReadOnlyList<PanelGroup> panelGroups,
        IReadOnlyDictionary<PanelGroup, List<PanelGroup>>
            nestedVertex16Bindings
    )
    {
        List<DwgLayoutSizeSnapshot> result = new();

        foreach (RecognizedPanelContext panelContext in
            FindRecognizedPanelContexts(
                panelGroups,
                nestedVertex16Bindings
            ))
        {
            if (!TryReadPanelAssemblySize(
                    panelContext.PanelGroups,
                    out double width,
                    out double height,
                    out double? thickness
                ))
            {
                continue;
            }

            result.Add(new DwgLayoutSizeSnapshot
            {
                LayoutName = panelContext.LayoutName,
                Sequence = panelContext.Sequence,
                Width = width,
                Height = height,
                Thickness = thickness
            });
        }

        return result;
    }

    private static List<RecognizedPanelContext>
        FindRecognizedPanelContexts(
            IReadOnlyList<PanelGroup> panelGroups,
            IReadOnlyDictionary<PanelGroup, List<PanelGroup>>
                originalNestedVertex16Bindings
        )
    {
        List<PanelGroup> normalPanels = panelGroups
            .Where(panel => !panel.IsThicknessPanel)
            .ToList();

        Dictionary<PanelGroup, List<PanelGroup>> nestedBindings =
            normalPanels.ToDictionary(
                panel => panel,
                panel => originalNestedVertex16Bindings.TryGetValue(
                    panel,
                    out List<PanelGroup>? nestedPanels)
                        ? nestedPanels
                            .Where(normalPanels.Contains)
                            .ToList()
                        : new List<PanelGroup>()
            );

        HashSet<PanelGroup> nestedPanels = nestedBindings
            .SelectMany(binding => binding.Value)
            .ToHashSet();

        List<PanelGroup> mainPanels = normalPanels
            .Where(panel => !nestedPanels.Contains(panel))
            .OrderBy(panel => panel.BasePolyline.MinX)
            .ThenBy(panel => panel.BasePolyline.MinY)
            .ToList();

        if (mainPanels.Count == 0)
        {
            return new List<RecognizedPanelContext>();
        }

        List<PanelGroup> thicknessPanels = panelGroups
            .Where(panel => panel.IsThicknessPanel)
            .ToList();

        Dictionary<PanelGroup, List<PanelGroup>> thicknessBindings =
            BindThicknessPanelsToMainPanels(
                mainPanels,
                thicknessPanels
            );

        List<RecognizedPanelContext> result = new();

        for (int index = 0; index < mainPanels.Count; index++)
        {
            PanelGroup mainPanel = mainPanels[index];
            List<PanelGroup> groupedPanels = new() { mainPanel };
            groupedPanels.AddRange(nestedBindings[mainPanel]);
            groupedPanels.AddRange(thicknessBindings[mainPanel]);

            result.Add(new RecognizedPanelContext
            {
                LayoutName = "치구",
                Sequence = index + 1,
                PanelGroups = groupedPanels.Distinct().ToList()
            });
        }

        return result;
    }

    private static bool TryReadPanelAssemblySize(
        IReadOnlyList<PanelGroup> groupedPanels,
        out double width,
        out double height,
        out double? thickness
    )
    {
        width = 0.0;
        height = 0.0;
        thickness = null;

        if (groupedPanels.Count == 0)
        {
            return false;
        }

        try
        {
            CurrentDimensionValues current =
                ReadCurrentDimensionValues(groupedPanels);

            width = current.Width;
            height = current.Height;
            thickness = current.Thickness;
            return true;
        }
        catch
        {
            // 치수 객체가 없는 묶음은 패널 외곽 크기로 보완한다.
        }

        PanelGroup? mainPanel = groupedPanels
            .Where(panel => !panel.IsThicknessPanel)
            .Where(panel => panel.BasePolyline.HasBoundingBox)
            .OrderByDescending(panel =>
                panel.BasePolyline.Width *
                panel.BasePolyline.Height
            )
            .FirstOrDefault();

        if (mainPanel == null)
        {
            return false;
        }

        width = mainPanel.BasePolyline.Width;
        height = mainPanel.BasePolyline.Height;

        foreach (PanelGroup thicknessPanel in groupedPanels
            .Where(panel => panel.IsThicknessPanel))
        {
            DimensionValueInfo? dimension =
                GetThicknessPanelDimension(thicknessPanel);

            double candidate = dimension?.Value ?? Math.Min(
                thicknessPanel.BasePolyline.Width,
                thicknessPanel.BasePolyline.Height
            );

            if (candidate > 0.0 &&
                (!thickness.HasValue || candidate > thickness.Value))
            {
                thickness = candidate;
            }
        }

        return width > 0.0 && height > 0.0;
    }

    /// <summary>
    /// UI에서 전달한 파일 하나와 목표 치수로 기존 수정 과정을 실행한다.
    /// </summary>
    private static string ConvertDwgFileFromUi(
        DwgConversionRequest request
    )
    {
        var context = LoadDwgProcessingContext(
            request.InputPath,
            request.DebugOutputEnabled
        );

        CadDocument document = context.Document;
        DrawingData drawingData = context.DrawingData;
        List<PanelGroup> panelGroups = context.PanelGroups;
        Dictionary<PanelGroup, List<PanelGroup>>
            originalNestedVertex16Bindings = context.NestedVertex16Bindings;
        CurrentDimensionValues currentValues = context.CurrentValues;

        ResizeInput resizeInput = new()
        {
            TargetWidth = request.TargetWidth,
            TargetHeight = request.TargetHeight,
            TargetThickness = request.TargetThickness
        };

        if (request.LayoutTargets.Count > 0)
        {
            ApplyLayoutSpecificResizes(
                drawingData,
                panelGroups,
                originalNestedVertex16Bindings,
                currentValues,
                resizeInput,
                request.LayoutTargets,
                request.NormalPanelGap,
                request.ThicknessPanelGap,
                request.ThicknessDeleteThreshold
            );
        }
        else
        {
            ApplyGlobalResize(
                drawingData,
                panelGroups,
                originalNestedVertex16Bindings,
                currentValues,
                resizeInput,
                request.NormalPanelGap,
                request.ThicknessPanelGap,
                request.ThicknessDeleteThreshold
            );
        }

        string outputDirectory = request.OutputDirectory;

        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            outputDirectory =
                Path.GetDirectoryName(request.InputPath)
                ?? throw new Exception("입력 DWG 파일의 폴더를 찾지 못했습니다.");
        }

        Directory.CreateDirectory(outputDirectory);

        string fileName =
            Path.GetFileNameWithoutExtension(request.InputPath);

        string outputPath = Path.Combine(
            outputDirectory,
            $"{fileName}_{resizeInput.TargetWidth:0.###}x" +
            $"{resizeInput.TargetHeight:0.###}" +
            (resizeInput.TargetThickness.HasValue
                ? $"x{resizeInput.TargetThickness.Value:0.###}"
                : string.Empty) +
            "_v2.dwg"
        );

        outputPath = GetAvailableOutputPath(outputPath);

        SaveAsNewDwg(
            document,
            outputPath
        );

        return outputPath;
    }

    private static void ApplyGlobalResize(
        DrawingData drawingData,
        List<PanelGroup> panelGroups,
        IReadOnlyDictionary<PanelGroup, List<PanelGroup>>
            originalNestedVertex16Bindings,
        CurrentDimensionValues currentValues,
        ResizeInput resizeInput,
        double normalPanelGap,
        double thicknessPanelGap,
        double thicknessDeleteThreshold
    )
    {
        double effectiveTargetThickness =
            resizeInput.TargetThickness ??
            currentValues.Thickness ??
            double.PositiveInfinity;

        if (effectiveTargetThickness <= thicknessDeleteThreshold)
        {
            RemoveThicknessPanelGroups(drawingData, panelGroups);
        }

        List<ChiguCircleBoltBinding> chiguCircleBoltBindings =
            FindChiguCircleBoltBindings(panelGroups);

        ApplyPanelResize(
            drawingData,
            panelGroups,
            currentValues,
            resizeInput
        );

        ResizeChiguCirclesAroundBoltHoles(
            chiguCircleBoltBindings,
            resizeInput.TargetWidth,
            resizeInput.TargetHeight
        );

        ArrangePanelGroupsWithGap(
            panelGroups,
            normalPanelGap,
            thicknessPanelGap,
            originalNestedVertex16Bindings
        );

        ResizeChiguCirclesAroundBoltHoles(
            chiguCircleBoltBindings,
            resizeInput.TargetWidth,
            resizeInput.TargetHeight
        );

        ShowBoltHoleClearanceWarnings(panelGroups, 3.9);
    }

    private static void ApplyLayoutSpecificResizes(
        DrawingData drawingData,
        IReadOnlyList<PanelGroup> allPanelGroups,
        IReadOnlyDictionary<PanelGroup, List<PanelGroup>>
            originalNestedVertex16Bindings,
        CurrentDimensionValues globalCurrentValues,
        ResizeInput globalResizeInput,
        IReadOnlyList<DwgLayoutResizeTarget> targets,
        double normalPanelGap,
        double thicknessPanelGap,
        double thicknessDeleteThreshold
    )
    {
        List<RecognizedPanelContext> recognizedPanels =
            FindRecognizedPanelContexts(
                allPanelGroups,
                originalNestedVertex16Bindings
            );

        List<PanelGroup> activePanelGroups = allPanelGroups.ToList();
        HashSet<PanelGroup> overriddenPanels = new();
        List<(
            List<ChiguCircleBoltBinding> Bindings,
            double TargetWidth,
            double TargetHeight
        )> circleResizeJobs = new();

        foreach (DwgLayoutResizeTarget target in targets)
        {
            RecognizedPanelContext? panelContext =
                recognizedPanels.FirstOrDefault(item =>
                item.Sequence == target.Sequence &&
                string.Equals(
                    item.LayoutName,
                    target.LayoutName,
                    StringComparison.OrdinalIgnoreCase
                ));

            if (panelContext == null ||
                panelContext.PanelGroups.Count == 0)
            {
                throw new Exception(
                    $"{target.LayoutName} {target.Sequence}의 " +
                    "패널을 찾지 못했습니다. 파일을 새로고침한 뒤 다시 시도하세요."
                );
            }

            List<PanelGroup> layoutPanelGroups =
                panelContext.PanelGroups.ToList();
            overriddenPanels.UnionWith(layoutPanelGroups);
            CurrentDimensionValues currentValues;

            try
            {
                currentValues =
                    ReadCurrentDimensionValues(layoutPanelGroups);
            }
            catch (Exception ex)
            {
                throw new Exception(
                    $"{target.LayoutName} {target.Sequence}의 " +
                    $"현재 치수를 읽지 못했습니다. {ex.Message}",
                    ex
                );
            }

            double? effectiveLayoutThickness =
                target.TargetThickness ??
                globalResizeInput.TargetThickness;

            ResizeInput resizeInput = new()
            {
                TargetWidth =
                    target.TargetWidth ?? globalResizeInput.TargetWidth,
                TargetHeight =
                    target.TargetHeight ?? globalResizeInput.TargetHeight,
                TargetThickness = effectiveLayoutThickness
            };

            double effectiveTargetThickness =
                resizeInput.TargetThickness ??
                currentValues.Thickness ??
                double.PositiveInfinity;

            // 고급 설정에서 두께를 직접 입력했다면 그 값 자체가 목표이므로
            // 설정한 높이 이하 자동 삭제 규칙보다 우선한다.
            if (!target.TargetThickness.HasValue &&
                effectiveTargetThickness <= thicknessDeleteThreshold)
            {
                List<PanelGroup> panelsBeforeRemoval =
                    layoutPanelGroups.ToList();
                RemoveThicknessPanelGroups(
                    drawingData,
                    layoutPanelGroups
                );
                HashSet<PanelGroup> removedPanels = panelsBeforeRemoval
                    .Except(layoutPanelGroups)
                    .ToHashSet();
                activePanelGroups.RemoveAll(removedPanels.Contains);
            }

            List<ChiguCircleBoltBinding> circleBindings =
                FindChiguCircleBoltBindings(layoutPanelGroups);

            ApplyPanelResize(
                drawingData,
                layoutPanelGroups,
                currentValues,
                resizeInput
            );

            ResizeChiguCirclesAroundBoltHoles(
                circleBindings,
                resizeInput.TargetWidth,
                resizeInput.TargetHeight
            );

            circleResizeJobs.Add((
                circleBindings,
                resizeInput.TargetWidth,
                resizeInput.TargetHeight
            ));
        }

        // 고급 설정 대상이 아닌 나머지 패널은 기존 전체 목표값으로 변환한다.
        List<PanelGroup> defaultPanelGroups = activePanelGroups
            .Where(panel => !overriddenPanels.Contains(panel))
            .ToList();

        if (defaultPanelGroups.Count > 0)
        {
            double effectiveGlobalThickness =
                globalResizeInput.TargetThickness ??
                globalCurrentValues.Thickness ??
                double.PositiveInfinity;

            if (effectiveGlobalThickness <= thicknessDeleteThreshold)
            {
                List<PanelGroup> panelsBeforeRemoval =
                    defaultPanelGroups.ToList();
                RemoveThicknessPanelGroups(
                    drawingData,
                    defaultPanelGroups
                );
                HashSet<PanelGroup> removedPanels = panelsBeforeRemoval
                    .Except(defaultPanelGroups)
                    .ToHashSet();
                activePanelGroups.RemoveAll(removedPanels.Contains);
            }

            List<ChiguCircleBoltBinding> defaultCircleBindings =
                FindChiguCircleBoltBindings(defaultPanelGroups);

            ApplyPanelResize(
                drawingData,
                defaultPanelGroups,
                globalCurrentValues,
                globalResizeInput
            );

            ResizeChiguCirclesAroundBoltHoles(
                defaultCircleBindings,
                globalResizeInput.TargetWidth,
                globalResizeInput.TargetHeight
            );

            circleResizeJobs.Add((
                defaultCircleBindings,
                globalResizeInput.TargetWidth,
                globalResizeInput.TargetHeight
            ));
        }

        ArrangePanelGroupsWithGap(
            activePanelGroups,
            normalPanelGap,
            thicknessPanelGap,
            originalNestedVertex16Bindings
        );

        foreach (var job in circleResizeJobs)
        {
            ResizeChiguCirclesAroundBoltHoles(
                job.Bindings,
                job.TargetWidth,
                job.TargetHeight
            );
        }

        ShowBoltHoleClearanceWarnings(activePanelGroups, 3.9);
    }

    private static (
        CadDocument Document,
        DrawingData DrawingData,
        List<PanelGroup> PanelGroups,
        Dictionary<PanelGroup, List<PanelGroup>> NestedVertex16Bindings,
        CurrentDimensionValues CurrentValues
    ) LoadDwgProcessingContext(
        string dwgPath,
        bool saveReports
    )
    {
        if (string.IsNullOrWhiteSpace(dwgPath) ||
            !File.Exists(dwgPath))
        {
            throw new FileNotFoundException(
                "처리할 DWG 파일을 찾지 못했습니다.",
                dwgPath
            );
        }

        CadDocument document = DwgReader.Read(dwgPath);
        DrawingData drawingData = ReadDrawingData(document);

        List<PanelGroup> panelGroups = FindPanelGroups(
            drawingData,
            30.0
        );

        ClassifyThicknessPanels(panelGroups);

        Dictionary<PanelGroup, List<PanelGroup>>
            originalNestedVertex16Bindings =
                BindNestedVertex16Panels(
                    panelGroups
                        .Where(panel => !panel.IsThicknessPanel)
                        .ToList()
                );

        if (saveReports)
        {
            string directory =
                Path.GetDirectoryName(dwgPath)
                ?? throw new Exception("선택한 DWG 파일의 폴더를 찾지 못했습니다.");

            string fileName =
                Path.GetFileNameWithoutExtension(dwgPath);

            SaveEntityReport(
                drawingData,
                Path.Combine(
                    directory,
                    $"{fileName}_objects_v2.txt"
                )
            );

            SavePanelGroupReport(
                panelGroups,
                Path.Combine(
                    directory,
                    $"{fileName}_panels_v2.txt"
                )
            );
        }

        CurrentDimensionValues currentValues =
            ReadCurrentDimensionValues(panelGroups);

        return (
            document,
            drawingData,
            panelGroups,
            originalNestedVertex16Bindings,
            currentValues
        );
    }

    /*
     * 이전 단일 파일 선택/입력창 기반 Main 흐름은 UI 일괄 처리 방식으로 교체했다.
     * 실제 도면 수정 규칙은 ConvertDwgFileFromUi에서 동일한 순서로 호출한다.
     */
    private static void LegacySingleFileMainRemoved()
    {
        try
        {
            string? dwgPath = SelectDwgFile();

            if (string.IsNullOrWhiteSpace(dwgPath))
            {
                return;
            }

            CadDocument document = DwgReader.Read(dwgPath);

            DrawingData drawingData = ReadDrawingData(document);

            string directory =
                Path.GetDirectoryName(dwgPath)
                ?? throw new Exception("선택한 DWG 파일의 폴더를 찾지 못했습니다.");

            string fileName =
                Path.GetFileNameWithoutExtension(dwgPath);

            //도형 위치 출력 txt 파일
            string reportPath = Path.Combine(
                directory,
                $"{fileName}_objects_v2.txt"
            );

            SaveEntityReport(
                drawingData,
                reportPath
            );

            // 패널 기준 객체:
            // Layer="치구", POLYLINE 계열, 실제 표시 색상=흰색(ACI 7)
            // 기준 폴리선의 외곽을 사방 30만큼 확장한 범위에
            // 걸치는 모든 객체를 같은 패널로 묶는다.
            List<PanelGroup> panelGroups = FindPanelGroups(
                drawingData,
                30.0
            );

            // 두께 패널은 도면에 있을 수도 있고 없을 수도 있다.
            // 가로/세로 비율이 충분히 큰 패널만 선택적으로 두께 패널로 표시한다.
            // 해당 조건을 만족하는 패널이 하나도 없어도 예외 없이 계속 진행한다.
            ClassifyThicknessPanels(
                panelGroups
            );

            // 크기 수정 전에 바깥 사각형 안에 닫힌 4·8꼭짓점 도형이 있는
            // 패널과 그 안의
            // 16꼭짓점 패널 관계를 기억한다. 재정렬할 때 둘을 같이 이동시킨다.
            Dictionary<PanelGroup, List<PanelGroup>>
                originalNestedVertex16Bindings =
                    BindNestedVertex16Panels(
                        panelGroups
                            .Where(panel => !panel.IsThicknessPanel)
                            .ToList()
                    );

            //패널안의 객체 출력 txt 파일
            string panelReportPath = Path.Combine(
                directory,
                $"{fileName}_panels_v2.txt"
            );

            SavePanelGroupReport(
                panelGroups,
                panelReportPath
            );

            // 수정 UI에 표시할 현재값은 폴리선 크기가 아니라 DWG 치수값으로 읽는다.
            // X/Y는 일반 패널 중 면적이 가장 큰 사각형 패널의 가로/세로 치수,
            // 두께는 두께 패널에 포함된 짧은 방향 치수에서 가져온다.
            CurrentDimensionValues currentValues =
                ReadCurrentDimensionValues(panelGroups);

            ResizeInput? resizeInput = ShowResizeInputDialog(
                currentValues
            );

            if (resizeInput == null)
            {
                return;
            }


            // 목표 높이(두께)가 35 이하이면 두께 패널 묶음을 통째로 삭제한다.
            // 기준 외곽뿐 아니라 빨간 박스, 치수 및 패널에 묶인 모든 객체를 제거하고
            // 이후 크기 수정과 100 간격 재배치 대상에서도 제외한다.
            double effectiveTargetThickness =
                resizeInput.TargetThickness ??
                currentValues.Thickness ??
                double.PositiveInfinity;

            bool thicknessPanelsRemoved =
                effectiveTargetThickness <= 35.0;


            if (thicknessPanelsRemoved)
            {
                RemoveThicknessPanelGroups(
                    drawingData,
                    panelGroups
                );
            }
            // 흰색 치구 원 안에 볼트 구멍 레이어 원이 있는 관계를
            // 도형 수정과 재배치 전에 기억한다.
            List<ChiguCircleBoltBinding> chiguCircleBoltBindings =
                FindChiguCircleBoltBindings(panelGroups);

            ApplyPanelResize(
                drawingData,
                panelGroups,
                currentValues,
                resizeInput
            );

            // 패널 간격 계산에 수정된 치구 원 크기도 반영되게
            // 재배치 전에 먼저 목표 지름과 볼트 중심을 적용한다.
            ResizeChiguCirclesAroundBoltHoles(
                chiguCircleBoltBindings,
                resizeInput.TargetWidth,
                resizeInput.TargetHeight
            );

            // 크기와 치수 수정이 끝난 뒤, 현재 패널 외곽 기준으로
            // 왼쪽부터 패널 사이 간격을 정확히 100으로 재배치한다.
            ArrangePanelGroupsWithGap(
                panelGroups,
                100.0,
                30.0,
                originalNestedVertex16Bindings
            );

            // 재배치가 모두 끝난 최종 볼트 구멍 중심을 기준으로
            // 기존 흰색 치구 원의 중심과 지름을 다시 설정한다.
            ResizeChiguCirclesAroundBoltHoles(
                chiguCircleBoltBindings,
                resizeInput.TargetWidth,
                resizeInput.TargetHeight
            );

            ShowBoltHoleClearanceWarnings(
                panelGroups,
                3.9
            );

            string outputPath = Path.Combine(
                directory,
                $"{fileName}_{resizeInput.TargetWidth:0.###}x" +
                $"{resizeInput.TargetHeight:0.###}" +
                (resizeInput.TargetThickness.HasValue
                    ? $"x{resizeInput.TargetThickness.Value:0.###}"
                    : string.Empty) +
                "_v2.dwg"
            );

            outputPath = GetAvailableOutputPath(outputPath);

            SaveAsNewDwg(
                document,
                outputPath
            );

            MessageBox.Show(
                "크기 및 치수 수정 완료\n\n" +
                $"저장 위치: {outputPath}\n\n" +
                $"X: {currentValues.Width:0.###} → {resizeInput.TargetWidth:0.###}\n" +
                $"Y: {currentValues.Height:0.###} → {resizeInput.TargetHeight:0.###}\n" +
                (thicknessPanelsRemoved
                    ? "두께: 목표값 35 이하 — 두께 패널 삭제"
                    : resizeInput.TargetThickness.HasValue && currentValues.Thickness.HasValue
                        ? $"두께: {currentValues.Thickness.Value:0.###} → {resizeInput.TargetThickness.Value:0.###}"
                        : "두께 패널 없음"),
                "완료",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information
            );
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                ex.ToString(),
                "오류",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error
            );
        }
    }

    /// <summary>
    /// 사용자가 처리할 DWG 파일 하나를 선택한다.
    /// </summary>
    private static string? SelectDwgFile()
    {
        using OpenFileDialog dialog = new()
        {
            Title = "수정할 DWG 파일 선택",
            Filter = "AutoCAD DWG 파일 (*.dwg)|*.dwg|모든 파일 (*.*)|*.*",
            Multiselect = false,
            CheckFileExists = true,
            CheckPathExists = true,
            RestoreDirectory = true
        };

        return dialog.ShowDialog() == DialogResult.OK
            ? dialog.FileName
            : null;
    }

    /// <summary>
    /// DWG 문서의 Model Space 객체를 프로그램에서 사용하기 쉬운 형태로 변환한다.
    /// </summary>
    private static DrawingData ReadDrawingData(
        CadDocument document
    )
    {
        List<EntityData> entities = document.Entities
            .Select(CreateEntityData)
            .ToList();

        return new DrawingData
        {
            Document = document,
            Version = document.Header.Version.ToString(),
            LayerCount = document.Layers.Count,
            BlockCount = document.BlockRecords.Count,
            EntityCount = entities.Count,
            Entities = entities
        };
    }

    /// <summary>
    /// CAD 객체 하나에서 공통 정보와 객체 종류별 좌표를 읽는다.
    /// </summary>
    private static EntityData CreateEntityData(
        Entity entity
    )
    {
        EntityData data = new()
        {
            Entity = entity,
            ObjectName = entity.ObjectName,
            Handle = entity.Handle.ToString(),
            LayerName = entity.Layer?.Name ?? string.Empty,
            ColorIndex = GetEffectiveColorIndex(entity)
        };

        switch (entity)
        {
            case Line line:
                data.StartX = line.StartPoint.X;
                data.StartY = line.StartPoint.Y;
                data.StartZ = line.StartPoint.Z;

                data.EndX = line.EndPoint.X;
                data.EndY = line.EndPoint.Y;
                data.EndZ = line.EndPoint.Z;
                break;

            case Arc arc:
                data.CenterX = arc.Center.X;
                data.CenterY = arc.Center.Y;
                data.CenterZ = arc.Center.Z;

                data.Radius = arc.Radius;
                data.Diameter = arc.Radius * 2.0;
                data.StartAngle = arc.StartAngle;
                data.EndAngle = arc.EndAngle;
                break;

            case Circle circle:
                data.CenterX = circle.Center.X;
                data.CenterY = circle.Center.Y;
                data.CenterZ = circle.Center.Z;

                data.Radius = circle.Radius;
                data.Diameter = circle.Radius * 2.0;
                break;

            case LwPolyline polyline:
                data.IsClosed = polyline.IsClosed;

                data.Vertices = polyline.Vertices
                    .Select(vertex => new PointData
                    {
                        X = vertex.Location.X,
                        Y = vertex.Location.Y,
                        Z = 0.0,
                        Bulge = vertex.Bulge
                    })
                    .ToList();
                break;

            case Polyline2D polyline:
                data.IsClosed = polyline.IsClosed;

                data.Vertices = polyline.Vertices
                    .Select(vertex => new PointData
                    {
                        X = vertex.Location.X,
                        Y = vertex.Location.Y,
                        Z = vertex.Location.Z,
                        Bulge = 0.0
                    })
                    .ToList();
                break;

            case TextEntity text:
                data.TextValue = text.Value;
                data.InsertX = text.InsertPoint.X;
                data.InsertY = text.InsertPoint.Y;
                data.InsertZ = text.InsertPoint.Z;
                break;

            case MText mtext:
                data.TextValue = mtext.Value;
                data.InsertX = mtext.InsertPoint.X;
                data.InsertY = mtext.InsertPoint.Y;
                data.InsertZ = mtext.InsertPoint.Z;
                break;

            case Insert insert:
                data.BlockName = insert.Block?.Name ?? string.Empty;
                data.InsertX = insert.InsertPoint.X;
                data.InsertY = insert.InsertPoint.Y;
                data.InsertZ = insert.InsertPoint.Z;
                break;

            case DimensionAligned dimension:
                ReadAlignedDimensionData(
                    data,
                    dimension
                );
                break;

            case Dimension dimension:
                data.TextValue = dimension.Text;
                data.TextPositionX = dimension.TextMiddlePoint.X;
                data.TextPositionY = dimension.TextMiddlePoint.Y;
                data.TextPositionZ = dimension.TextMiddlePoint.Z;
                break;
        }

        ReadBoundingBox(
            data,
            entity
        );

        return data;
    }

    /// <summary>
    /// 정렬 치수의 측정점, 치수선 위치 및 문자 위치를 저장한다.
    /// </summary>
    private static void ReadAlignedDimensionData(
        EntityData data,
        DimensionAligned dimension
    )
    {
        data.TextValue = dimension.Text;

        data.FirstPointX = dimension.FirstPoint.X;
        data.FirstPointY = dimension.FirstPoint.Y;
        data.FirstPointZ = dimension.FirstPoint.Z;

        data.SecondPointX = dimension.SecondPoint.X;
        data.SecondPointY = dimension.SecondPoint.Y;
        data.SecondPointZ = dimension.SecondPoint.Z;

        data.DefinitionPointX = dimension.DefinitionPoint.X;
        data.DefinitionPointY = dimension.DefinitionPoint.Y;
        data.DefinitionPointZ = dimension.DefinitionPoint.Z;

        data.TextPositionX = dimension.TextMiddlePoint.X;
        data.TextPositionY = dimension.TextMiddlePoint.Y;
        data.TextPositionZ = dimension.TextMiddlePoint.Z;
    }

    /// <summary>
    /// 객체가 지원하는 경우 실제 바운딩박스와 중심, 가로 및 세로 크기를 저장한다.
    /// </summary>
    private static void ReadBoundingBox(
        EntityData data,
        Entity entity
    )
    {
        try
        {
            var box = entity.GetBoundingBox();

            data.HasBoundingBox = true;

            data.MinX = box.Min.X;
            data.MinY = box.Min.Y;
            data.MinZ = box.Min.Z;

            data.MaxX = box.Max.X;
            data.MaxY = box.Max.Y;
            data.MaxZ = box.Max.Z;

            data.Width = Math.Abs(box.Max.X - box.Min.X);
            data.Height = Math.Abs(box.Max.Y - box.Min.Y);
            data.Depth = Math.Abs(box.Max.Z - box.Min.Z);

            data.CenterBoxX = (box.Min.X + box.Max.X) / 2.0;
            data.CenterBoxY = (box.Min.Y + box.Max.Y) / 2.0;
            data.CenterBoxZ = (box.Min.Z + box.Max.Z) / 2.0;
        }
        catch
        {
            data.HasBoundingBox = false;
        }
    }

    /// <summary>
    /// 현재 수집된 모든 객체 정보를 TXT 파일로 출력한다.
    /// 이후 객체 탐색 규칙을 만들 때 이 파일의 Handle, 레이어, 좌표 및 크기를 사용한다.
    /// </summary>
    private static void SaveEntityReport(
        DrawingData drawingData,
        string outputPath
    )
    {
        using StreamWriter writer = new(
            outputPath,
            false
        );

        writer.WriteLine($"DWG 버전: {drawingData.Version}");
        writer.WriteLine($"레이어 수: {drawingData.LayerCount}");
        writer.WriteLine($"블록 수: {drawingData.BlockCount}");
        writer.WriteLine($"Model Space 객체 수: {drawingData.EntityCount}");
        writer.WriteLine();

        for (int index = 0;
             index < drawingData.Entities.Count;
             index++)
        {
            EntityData entity = drawingData.Entities[index];

            writer.WriteLine(
                $"[{index}] 종류={entity.ObjectName}, " +
                $"Handle={entity.Handle}, " +
                $"Layer={entity.LayerName}, " +
                $"ColorIndex={entity.ColorIndex}"
            );

            WriteEntityCoordinates(
                writer,
                entity
            );

            if (entity.HasBoundingBox)
            {
                writer.WriteLine(
                    "  Bounds=" +
                    $"Min({entity.MinX:F6}, {entity.MinY:F6}, {entity.MinZ:F6}), " +
                    $"Max({entity.MaxX:F6}, {entity.MaxY:F6}, {entity.MaxZ:F6})"
                );

                writer.WriteLine(
                    "  Size=" +
                    $"Width={entity.Width:F6}, " +
                    $"Height={entity.Height:F6}, " +
                    $"Depth={entity.Depth:F6}, " +
                    "Center=" +
                    $"({entity.CenterBoxX:F6}, {entity.CenterBoxY:F6}, {entity.CenterBoxZ:F6})"
                );
            }
            else
            {
                writer.WriteLine("  Bounds=지원하지 않음");
            }

            writer.WriteLine();
        }
    }

    /// <summary>
    /// 객체 종류별 핵심 좌표를 보고서에 기록한다.
    /// </summary>
    private static void WriteEntityCoordinates(
        StreamWriter writer,
        EntityData entity
    )
    {
        switch (entity.ObjectName)
        {
            case "LINE":
                writer.WriteLine(
                    "  Start=" +
                    $"({entity.StartX:F6}, {entity.StartY:F6}, {entity.StartZ:F6})"
                );
                writer.WriteLine(
                    "  End=" +
                    $"({entity.EndX:F6}, {entity.EndY:F6}, {entity.EndZ:F6})"
                );
                break;

            case "ARC":
                writer.WriteLine(
                    "  Center=" +
                    $"({entity.CenterX:F6}, {entity.CenterY:F6}, {entity.CenterZ:F6})"
                );
                writer.WriteLine(
                    $"  Radius={entity.Radius:F6}, " +
                    $"Diameter={entity.Diameter:F6}, " +
                    $"StartAngle={entity.StartAngle:F6}, " +
                    $"EndAngle={entity.EndAngle:F6}"
                );
                break;

            case "CIRCLE":
                writer.WriteLine(
                    "  Center=" +
                    $"({entity.CenterX:F6}, {entity.CenterY:F6}, {entity.CenterZ:F6})"
                );
                writer.WriteLine(
                    $"  Radius={entity.Radius:F6}, " +
                    $"Diameter={entity.Diameter:F6}"
                );
                break;

            case "LWPOLYLINE":
            case "POLYLINE2D":
                writer.WriteLine(
                    $"  Closed={entity.IsClosed}, " +
                    $"VertexCount={entity.Vertices.Count}"
                );

                for (int i = 0;
                     i < entity.Vertices.Count;
                     i++)
                {
                    PointData point = entity.Vertices[i];

                    writer.WriteLine(
                        $"  Vertex[{i}]=" +
                        $"({point.X:F6}, {point.Y:F6}, {point.Z:F6}), " +
                        $"Bulge={point.Bulge:F12}"
                    );
                }
                break;

            case "TEXT":
            case "MTEXT":
                writer.WriteLine(
                    "  Insert=" +
                    $"({entity.InsertX:F6}, {entity.InsertY:F6}, {entity.InsertZ:F6})"
                );
                writer.WriteLine($"  Text=\"{entity.TextValue}\"");
                break;

            case "INSERT":
                writer.WriteLine($"  Block={entity.BlockName}");
                writer.WriteLine(
                    "  Insert=" +
                    $"({entity.InsertX:F6}, {entity.InsertY:F6}, {entity.InsertZ:F6})"
                );
                break;

            case "DIMENSION":
                writer.WriteLine($"  Text=\"{entity.TextValue}\"");
                writer.WriteLine(
                    "  FirstPoint=" +
                    $"({entity.FirstPointX:F6}, {entity.FirstPointY:F6}, {entity.FirstPointZ:F6})"
                );
                writer.WriteLine(
                    "  SecondPoint=" +
                    $"({entity.SecondPointX:F6}, {entity.SecondPointY:F6}, {entity.SecondPointZ:F6})"
                );
                writer.WriteLine(
                    "  DefinitionPoint=" +
                    $"({entity.DefinitionPointX:F6}, {entity.DefinitionPointY:F6}, {entity.DefinitionPointZ:F6})"
                );
                writer.WriteLine(
                    "  TextPosition=" +
                    $"({entity.TextPositionX:F6}, {entity.TextPositionY:F6}, {entity.TextPositionZ:F6})"
                );
                break;
        }
    }


    /// <summary>
    /// 엔티티의 실제 표시 색상 ACI 번호를 구한다.
    /// 객체 색상이 ByLayer(256)이면 레이어 색상을 사용한다.
    /// ACadSharp 버전별 Color 구조 차이를 피하기 위해 리플렉션으로 읽는다.
    /// </summary>
    private static short GetEffectiveColorIndex(
        Entity entity
    )
    {
        short entityColor = ReadColorIndex(
            entity,
            "Color"
        );

        if (entityColor != 256 && entityColor >= 0)
        {
            return entityColor;
        }

        if (entity.Layer != null)
        {
            short layerColor = ReadColorIndex(
                entity.Layer,
                "Color"
            );

            if (layerColor >= 0)
            {
                return layerColor;
            }
        }

        return entityColor;
    }

    private static short ReadColorIndex(
        object source,
        string propertyName
    )
    {
        try
        {
            object? color = source
                .GetType()
                .GetProperty(propertyName)?
                .GetValue(source);

            if (color == null)
            {
                return -1;
            }

            object? indexValue = color
                .GetType()
                .GetProperty("Index")?
                .GetValue(color);

            if (indexValue == null)
            {
                return -1;
            }

            return Convert.ToInt16(indexValue);
        }
        catch
        {
            return -1;
        }
    }

    /// <summary>
    /// 흰색 치구 폴리선을 각각 패널 기준으로 지정한다.
    /// 기준 외곽에서 사방 searchMargin 이내에 걸치는 모든 객체를 묶는다.
    /// 최종 포함 객체가 3개 이상인 경우에만 패널로 등록한다.
    /// </summary>
    private static List<PanelGroup> FindPanelGroups(
        DrawingData drawingData,
        double searchMargin
    )
    {
        if (searchMargin < 0.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(searchMargin)
            );
        }

        List<EntityData> allWhiteChiguPolylines = drawingData.Entities
            .Where(IsWhiteChiguPolyline)
            .Where(x => x.HasBoundingBox)
            .ToList();

        // 원형 기준은 다음 둘 중 하나만 만족하면 사용한다(OR 조건).
        // 1. 흰색 치구 원
        // 2. 내부에 볼트 구멍 원이 있는 일반 원
        // 볼트 구멍 원 자체는 외곽 기준으로 사용하지 않는다.
        List<EntityData> allCirclePanelBases = drawingData.Entities
            .Where(entity => entity.Entity is Circle)
            .Where(entity => !IsBoltHoleCircle(entity))
            // 큰 흰색 치구 폴리선 내부의 원은 그 패널의 구성원이다.
            // 내부 원 하나를 별도 기준 패널로 중복 인식하지 않는다.
            .Where(circle => !allWhiteChiguPolylines.Any(outer =>
                IsCompletelyInside(circle, outer, 0.001)
            ))
            .Where(circle =>
                IsWhiteChiguCircle(circle) ||
                drawingData.Entities.Any(entity =>
                    !ReferenceEquals(entity, circle) &&
                    IsBoltHoleCircle(entity) &&
                    IsEntityInsideCircle(entity, circle, 0.001)
                )
            )
            .ToList();

        // 다른 흰색 치구 폴리선 안에 완전히 들어가는 일반 사각형은
        // 독립 일반 패널 기준이 아니라 내부 사각형으로 취급한다.
        // 단, 닫힌 16꼭짓점 LWPOLYLINE은 사각형 안에 들어 있어도
        // 별도의 독립 패널 기준으로 승격한다.
        List<EntityData> allPanelBases = allWhiteChiguPolylines
            .Where(candidate =>
                IsVertex16PanelBase(candidate) ||
                !allWhiteChiguPolylines.Any(other =>
                    !ReferenceEquals(candidate, other) &&
                    IsCompletelyInside(candidate, other, 0.001)
                )
            )
            .Concat(allCirclePanelBases)
            .GroupBy(entity => entity.Handle)
            .Select(group => group.First())
            .ToList();

        // 패널 탐색 순서만 안정적으로 유지하기 위한 후보 목록이다.
        // 여기서는 폴리선 외곽 크기로 두께 패널을 확정하지 않는다.
        // 실제 두께 패널 여부와 방향은 모든 패널에 가로/세로 치수를
        // 배정한 뒤 ClassifyThicknessPanels에서 치수값으로 결정한다.
        // 다른 흰색 폴리선 안에 들어가 allPanelBases에서 제외된 내부 도형을
        // 비정사각형이라는 이유로 독립 패널 후보에 다시 넣지 않는다.
        List<EntityData> priorityPanelBases = allPanelBases
            .Where(IsNonSquarePolylineSearchCandidate)
            .OrderBy(x => x.MinX)
            .ThenByDescending(x => x.MaxY)
            .ToList();

        // 일반 패널 후보에서는 이미 두께 패널로 판정된 기준 객체를 제외한다.
        HashSet<string> priorityBaseHandles = priorityPanelBases
            .Select(x => x.Handle)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        List<EntityData> normalPanelBases = allPanelBases
            .Where(x => !priorityBaseHandles.Contains(x.Handle))
            // 일반 폴리선 기준을 모두 검사한 뒤 원형 기준을 마지막에 검사한다.
            // bool 오름차순은 false(폴리선) 다음 true(원) 순서가 된다.
            .OrderBy(entity => entity.Entity is Circle)
            .ThenByDescending(IsVertex16PanelBase)
            .ThenBy(x => x.MinX)
            .ThenByDescending(x => x.MaxY)
            .ToList();

        // 모든 기준 폴리선 Handle을 따로 기억한다.
        // 어느 패널이 먼저 처리되더라도 다른 패널의 기준 객체는 사용 완료로 막지 않는다.
        HashSet<string> panelBaseHandles = priorityPanelBases
            .Concat(normalPanelBases)
            .Select(x => x.Handle)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        List<PanelGroup> result = new();

        // 먼저 확정된 패널의 모든 객체 Handle을 기록한다.
        // 이후 패널 검색에서는 이 객체들을 후보와 구성원 모두에서 제외한다.
        HashSet<string> assignedHandles = new(
            StringComparer.OrdinalIgnoreCase
        );

        void TryAddPanel(EntityData panelBase)
        {
            bool isVertex16Panel =
                IsVertex16PanelBase(panelBase);

            bool isCirclePanel =
                panelBase.Entity is Circle;

            // 다른 사각형 안에 들어 있지 않은 16꼭짓점만 독립 객체로 본다.
            // 바깥 사각형과 내부 4·8꼭짓점 도형을 가진 패널 안의
            // 16꼭짓점은 외부 치수를 가져오지 않는다.
            bool isIndependentVertex16Panel =
                isVertex16Panel &&
                !allWhiteChiguPolylines.Any(other =>
                    !ReferenceEquals(panelBase, other) &&
                    IsClosedFourVertexRectangle(other) &&
                    IsCompletelyInside(panelBase, other, 0.001)
                );

            // 같은 기준 객체를 중복 등록하는 것만 막는다.
            // 다른 패널이 먼저 주변 객체를 잡았더라도 기준 폴리선 자체는 계속 검사한다.
            if (result.Any(panel =>
                    string.Equals(
                        panel.BasePolyline.Handle,
                        panelBase.Handle,
                        StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            double searchMinX = panelBase.MinX - searchMargin;
            double searchMinY = panelBase.MinY - searchMargin;
            double searchMaxX = panelBase.MaxX + searchMargin;
            double searchMaxY = panelBase.MaxY + searchMargin;

            List<EntityData> members = drawingData.Entities
                // 기준 폴리선은 assignedHandles 상태와 관계없이 항상 포함한다.
                // 다른 패널 기준 객체 역시 선점 대상에서 제외해 패널 개수 제한이 생기지 않게 한다.
                // 단, 독립 16꼭짓점 패널 기준은 먼저 처리된 뒤 바깥 사각형
                // 패널의 구성원으로 다시 들어가지 않게 한다.
                .Where(x =>
                    ReferenceEquals(x, panelBase) ||
                    (isCirclePanel &&
                     IsEntityInsideCircle(x, panelBase, 0.001)) ||
                    (isIndependentVertex16Panel && x.Entity is Dimension) ||
                    (panelBaseHandles.Contains(x.Handle) &&
                     !IsVertex16PanelBase(x)) ||
                    !assignedHandles.Contains(x.Handle))
                .Where(x => IsEntityInsideOrTouchingBounds(
                    x,
                    searchMinX,
                    searchMinY,
                    searchMaxX,
                    searchMaxY
                ))
                // 16꼭짓점 패널은 기본적으로 자기 외곽 안의 객체만 소유한다.
                // 단, 다른 사각형 안에 들어 있지 않은 독립 16꼭짓점은
                // 앞 단계에서 확인한 외곽 확장 범위 30에 걸리는 치수만 추가로 포함한다.
                // 같은 범위의 선, 원, 문자 등 다른 외부 객체는 포함하지 않는다.
                .Where(x =>
                    !isVertex16Panel ||
                    ReferenceEquals(x, panelBase) ||
                    IsCompletelyInside(x, panelBase, 0.001) ||
                    (isIndependentVertex16Panel && x.Entity is Dimension)
                )
                // 원형 패널의 일반 구성원은 원 내부에 있는 객체만 포함한다.
                // 치수는 다른 패널과 동일하게 외곽 확장 범위에서 별도 재배정한다.
                .Where(x =>
                    !isCirclePanel ||
                    ReferenceEquals(x, panelBase) ||
                    x.Entity is Dimension ||
                    IsEntityInsideCircle(x, panelBase, 0.001)
                )
                // 기준 폴리선 자신은 포함한다.
                // 다른 흰색 치구 폴리선은 기준 패널 안에 완전히 들어간
                // 내부의 닫힌 폴리선일 때만 포함한다.
                .Where(x =>
                    ReferenceEquals(x, panelBase) ||
                    !IsWhiteChiguPolyline(x) ||
                    (isCirclePanel
                        ? IsEntityInsideCircle(x, panelBase, 0.001)
                        : IsCompletelyInside(x, panelBase, 0.001))
                )
                .GroupBy(x => x.Handle)
                .Select(group => group.First())
                .ToList();

            // 16꼭짓점 외곽은 내부 객체가 없어도 그 자체로 독립 패널이다.
            // 그 외 패널은 기준 객체를 제외한 구성원이 1개 이상이어야 한다.
            // 즉 기준 객체까지 포함하면 묶인 객체 수가 최소 2개여야 한다.
            int includedObjectCount = members.Count(member =>
                !ReferenceEquals(member, panelBase)
            );

            if (!isVertex16Panel && includedObjectCount < 1)
            {
                return;
            }

            double aspectRatio = GetPanelAspectRatio(panelBase);

            PanelGroup panel = new()
            {
                Number = result.Count + 1,
                BasePolyline = panelBase,
                SearchMargin = searchMargin,
                SearchMinX = searchMinX,
                SearchMinY = searchMinY,
                SearchMaxX = searchMaxX,
                SearchMaxY = searchMaxY,
                Entities = members,
                IsThicknessPanel = false,
                ThicknessDirection = ThicknessPanelDirection.None,
                AspectRatio = aspectRatio
            };

            // 독립 16꼭짓점의 확장 범위 30에 걸린 치수는 이 패널이 소유한다.
            // 앞에서 처리된 다른 패널에 같은 치수가 들어갔다면 중복되지 않게 제거한다.
            if (isIndependentVertex16Panel)
            {
                HashSet<string> dimensionHandles = members
                    .Where(entity => entity.Entity is Dimension)
                    .Select(entity => entity.Handle)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                foreach (PanelGroup existingPanel in result)
                {
                    existingPanel.Entities.RemoveAll(entity =>
                        dimensionHandles.Contains(entity.Handle)
                    );
                }
            }

            // 원형 패널 안의 볼트 구멍과 일반 구성원은 원형 패널이 소유한다.
            // 앞서 처리된 두께 패널에 같은 객체가 들어갔다면 중복을 제거한다.
            if (isCirclePanel)
            {
                HashSet<string> circleMemberHandles = members
                    .Where(entity => entity.Entity is not Dimension)
                    .Where(entity =>
                        ReferenceEquals(entity, panelBase) ||
                        IsEntityInsideCircle(
                            entity,
                            panelBase,
                            0.001
                        ))
                    .Select(entity => entity.Handle)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                foreach (PanelGroup existingPanel in result)
                {
                    existingPanel.Entities.RemoveAll(entity =>
                        !panelBaseHandles.Contains(entity.Handle) &&
                        circleMemberHandles.Contains(entity.Handle)
                    );
                }
            }

            result.Add(panel);

            // 일반 구성 객체만 이후 패널 자동 탐색에서 제외한다.
            // 다른 패널의 기준 폴리선은 절대 assignedHandles에 넣지 않아
            // 두께 패널이 몇 개든 모두 독립적으로 인식되게 한다.
            foreach (EntityData member in members)
            {
                // 치수는 패널 생성 순서대로 선점하지 않는다.
                // 모든 패널을 찾은 뒤 거리와 방향을 기준으로 다시 배정한다.
                if (member.Entity is Dimension)
                {
                    continue;
                }

                if (!panelBaseHandles.Contains(member.Handle) ||
                    ReferenceEquals(member, panelBase))
                {
                    assignedHandles.Add(member.Handle);
                }
            }
        }

        // 1. 비정사각형 폴리선 후보부터 패널 묶음을 만든다.
        // 이 순서는 객체 선점 안정화용이며 두께 패널 확정과는 무관하다.
        foreach (EntityData priorityBase in priorityPanelBases)
        {
            TryAddPanel(priorityBase);
        }

        // 2. 일반 폴리선 기준을 먼저, 원형 기준을 마지막에 검사한다.
        foreach (EntityData normalBase in normalPanelBases)
        {
            TryAddPanel(normalBase);
        }

        // 모든 패널 탐색이 끝난 뒤 치수 소속을 다시 결정한다.
        // 치수 재배정 후에도 기준 객체 외 구성원이 1개 미만인 일반
        // 패널은 제거한다. 제거된 패널이 치수를 선점했을 수 있으므로
        // 남은 패널을 대상으로 다시 배정하며 결과가 안정될 때까지 반복한다.
        while (result.Count > 0)
        {
            AssignDimensionsToPanels(
                drawingData,
                result,
                allWhiteChiguPolylines
            );

            // 두께 패널은 폴리선 바운딩 크기가 아니라 이 단계에서
            // 실제로 연결된 가로/세로 치수값의 비율로 판정한다.
            ClassifyThicknessPanels(result);

            int removedPanelCount = result.RemoveAll(panel =>
                !IsVertex16PanelBase(panel.BasePolyline) &&
                panel.Entities.Count(entity =>
                    !ReferenceEquals(entity, panel.BasePolyline)
                ) < 1
            );

            if (removedPanelCount == 0)
            {
                break;
            }
        }

        // 출력 순서는 도면상 왼쪽부터 다시 정렬하고 번호를 재지정한다.
        result = result
            .OrderBy(x => x.BasePolyline.MinX)
            .ThenByDescending(x => x.BasePolyline.MaxY)
            .ToList();

        for (int i = 0; i < result.Count; i++)
        {
            result[i].Number = i + 1;
        }

        return result;
    }

    private static void AssignDimensionsToPanels(
        DrawingData drawingData,
        IReadOnlyList<PanelGroup> panels,
        IReadOnlyList<EntityData> allWhiteChiguPolylines
    )
    {
        // 먼저 기존의 처리 순서 기반 치수 소속을 모두 제거한다.
        foreach (PanelGroup panel in panels)
        {
            panel.Entities.RemoveAll(entity =>
                entity.Entity is Dimension
            );
        }

        var candidates = drawingData.Entities
            .Where(entity => entity.Entity is Dimension)
            .SelectMany(dimension => panels
                .Where(panel => IsDimensionCandidateForPanel(
                    dimension,
                    panel,
                    allWhiteChiguPolylines
                ))
                .Select(panel => new
                {
                    Dimension = dimension,
                    Panel = panel,
                    Direction = GetDimensionDirection(dimension),
                    Score = GetDimensionPanelScore(
                        dimension,
                        panel.BasePolyline
                    )
                }))
            .Where(candidate =>
                candidate.Direction != DimensionDirection.Unknown
            )
            .OrderBy(candidate => candidate.Score)
            .ThenBy(candidate => candidate.Dimension.Handle)
            .ToList();

        HashSet<string> assignedDimensionHandles = new(
            StringComparer.OrdinalIgnoreCase
        );

        HashSet<string> occupiedPanelDirections = new(
            StringComparer.OrdinalIgnoreCase
        );

        foreach (var candidate in candidates)
        {
            string directionKey =
                $"{candidate.Panel.BasePolyline.Handle}:" +
                $"{candidate.Direction}";

            // 같은 치수는 하나의 패널에만 포함한다.
            if (assignedDimensionHandles.Contains(
                    candidate.Dimension.Handle) ||
                occupiedPanelDirections.Contains(directionKey))
            {
                continue;
            }

            candidate.Panel.Entities.Add(candidate.Dimension);
            assignedDimensionHandles.Add(candidate.Dimension.Handle);
            occupiedPanelDirections.Add(directionKey);
        }
    }

    private static bool IsDimensionCandidateForPanel(
        EntityData dimension,
        PanelGroup panel,
        IReadOnlyList<EntityData> allWhiteChiguPolylines
    )
    {
        // 일반 객체를 패널에 묶는 범위와 치수 탐색 범위를 분리한다.
        // 대형 도면은 치수선과 보조선이 패널 외곽에서 30보다 멀리
        // 떨어진 경우가 있어 기존 SearchMargin만 사용하면 좌우 두께판의
        // 가로/세로 치수 중 하나를 놓치고 독립 일반 패널로 오인한다.
        const double minimumDimensionSearchMargin = 60.0;
        double dimensionSearchMargin = Math.Max(
            panel.SearchMargin,
            minimumDimensionSearchMargin
        );

        if (!IsEntityInsideOrTouchingBounds(
                dimension,
                panel.BasePolyline.MinX - dimensionSearchMargin,
                panel.BasePolyline.MinY - dimensionSearchMargin,
                panel.BasePolyline.MaxX + dimensionSearchMargin,
                panel.BasePolyline.MaxY + dimensionSearchMargin
            ))
        {
            return false;
        }

        if (!IsVertex16PanelBase(panel.BasePolyline))
        {
            return true;
        }

        bool isIndependentVertex16Panel =
            !allWhiteChiguPolylines.Any(other =>
                !ReferenceEquals(panel.BasePolyline, other) &&
                IsClosedFourVertexRectangle(other) &&
                IsCompletelyInside(
                    panel.BasePolyline,
                    other,
                    0.001
                )
            );

        // 독립 16꼭짓점은 외곽 확장 범위 안의 치수를 사용할 수 있다.
        // 다른 패널 안에 든 16꼭짓점은 자기 외곽 안의 치수만 사용한다.
        return isIndependentVertex16Panel ||
               IsCompletelyInside(
                   dimension,
                   panel.BasePolyline,
                   0.001
               );
    }

    private static double GetDimensionPanelScore(
        EntityData dimension,
        EntityData panelBase
    )
    {
        double firstDistance = DistanceSquaredToPanelBounds(
            dimension.FirstPointX,
            dimension.FirstPointY,
            panelBase
        );

        double secondDistance = DistanceSquaredToPanelBounds(
            dimension.SecondPointX,
            dimension.SecondPointY,
            panelBase
        );

        double definitionDistance = DistanceSquaredToPanelBounds(
            dimension.DefinitionPointX,
            dimension.DefinitionPointY,
            panelBase
        );

        return firstDistance +
               secondDistance +
               definitionDistance * 0.15;
    }

    private static double DistanceSquaredToPanelBounds(
        double x,
        double y,
        EntityData panelBase
    )
    {
        double dx = 0.0;
        double dy = 0.0;

        if (x < panelBase.MinX)
        {
            dx = panelBase.MinX - x;
        }
        else if (x > panelBase.MaxX)
        {
            dx = x - panelBase.MaxX;
        }

        if (y < panelBase.MinY)
        {
            dy = panelBase.MinY - y;
        }
        else if (y > panelBase.MaxY)
        {
            dy = y - panelBase.MaxY;
        }

        // 점이 패널 바깥이면 패널 외곽까지의 최단거리를 사용한다.
        if (dx > 0.0 || dy > 0.0)
        {
            return dx * dx + dy * dy;
        }

        // 점이 패널 안에 있더라도 거리를 0으로 처리하지 않고
        // 네 변 중 가장 가까운 외곽선까지의 거리로 비교한다.
        // 내부 사각형과 외부 사각형이 겹쳐 인식될 때 실제 측정점이
        // 놓인 패널을 선택하기 위한 처리다.
        double edgeDistance = Math.Min(
            Math.Min(
                x - panelBase.MinX,
                panelBase.MaxX - x
            ),
            Math.Min(
                y - panelBase.MinY,
                panelBase.MaxY - y
            )
        );

        edgeDistance = Math.Max(0.0, edgeDistance);

        return edgeDistance * edgeDistance;

    }

    private static double GetPanelAspectRatio(
        EntityData panelBase
    )
    {
        DimensionBounds bounds =
            GetCurrentBounds(panelBase.Entity);

        double width =
            bounds.MaxX - bounds.MinX;

        double height =
            bounds.MaxY - bounds.MinY;

        double longSide =
            Math.Max(width, height);

        double shortSide =
            Math.Min(width, height);

        if (shortSide <= 0.000001)
        {
            return 0.0;
        }

        return longSide / shortSide;
    }

    private static bool IsCompletelyInside(
        EntityData inner,
        EntityData outer,
        double tolerance = 0.001
    )
    {
        if (!inner.HasBoundingBox || !outer.HasBoundingBox)
        {
            return false;
        }

        return
            inner.MinX >= outer.MinX - tolerance &&
            inner.MaxX <= outer.MaxX + tolerance &&
            inner.MinY >= outer.MinY - tolerance &&
            inner.MaxY <= outer.MaxY + tolerance;
    }

    /// <summary>
    /// 패널에 연결된 가로/세로 치수값의 비율로 두께 패널을 분류한다.
    /// 두 치수가 1:1이면 일반 패널, 1:1이 아니면 두께 패널이다.
    /// 더 짧은 치수축이 X이면 세로형, Y이면 가로형 두께 패널이다.
    /// </summary>
    private static void ClassifyThicknessPanels(
        IEnumerable<PanelGroup> panels
    )
    {
        List<PanelGroup> panelList = panels.ToList();

        Dictionary<PanelGroup, (
            DimensionValueInfo Horizontal,
            DimensionValueInfo Vertical
        )> axisDimensions = new();

        foreach (PanelGroup panel in panelList)
        {
            if (!TryGetPanelAxisDimensions(
                    panel,
                    out DimensionValueInfo? horizontalDimension,
                    out DimensionValueInfo? verticalDimension))
            {
                panel.IsThicknessPanel = false;
                panel.ThicknessDirection = ThicknessPanelDirection.None;
                panel.AspectRatio = 0.0;
                continue;
            }

            axisDimensions[panel] = (
                horizontalDimension!,
                verticalDimension!
            );
        }

        foreach (PanelGroup panel in panelList)
        {
            if (!axisDimensions.TryGetValue(
                    panel,
                    out var panelDimensions))
            {
                continue;
            }

            double horizontalValue = panelDimensions.Horizontal.Value;
            double verticalValue = panelDimensions.Vertical.Value;

            double normalizedHorizontal = Math.Round(
                horizontalValue,
                6,
                MidpointRounding.AwayFromZero
            );
            double normalizedVertical = Math.Round(
                verticalValue,
                6,
                MidpointRounding.AwayFromZero
            );

            double longSide = Math.Max(
                normalizedHorizontal,
                normalizedVertical
            );
            double shortSide = Math.Min(
                normalizedHorizontal,
                normalizedVertical
            );

            panel.AspectRatio =
                shortSide > 0.0
                    ? longSide / shortSide
                    : 0.0;

            // X/Y가 다른 모든 사각형을 두께 패널로 처리하면,
            // 200x200 원본을 220x210으로 수정한 뒤 다시 열었을 때
            // 정상 메인 패널까지 두께 패널로 오인식한다.
            //
            // 두께 패널은 다음 조건을 모두 만족할 때만 확정한다.
            // 1. 닫힌 4꼭짓점 사각형
            // 2. X/Y 치수가 정확히 1:1이 아님
            // 3. 긴 치수축과 중심축을 공유하면서 반대 축이 더 큰
            //    메인/일반 패널이 존재함(상·하 또는 좌·우 보조판 관계)
            panel.IsThicknessPanel =
                normalizedHorizontal != normalizedVertical &&
                IsClosedFourVertexRectangle(panel.BasePolyline) &&
                HasMatchingMainPanelForThickness(
                    panel,
                    normalizedHorizontal,
                    normalizedVertical,
                    panelList,
                    axisDimensions
                );

            if (!panel.IsThicknessPanel)
            {
                panel.ThicknessDirection = ThicknessPanelDirection.None;
            }
            else if (normalizedHorizontal < normalizedVertical)
            {
                // 가로 치수가 두께값인 50 x 70 패널: 좌우에 놓이는 세로형.
                panel.ThicknessDirection = ThicknessPanelDirection.Vertical;
            }
            else
            {
                // 세로 치수가 두께값인 70 x 50 패널: 위아래에 놓이는 가로형.
                panel.ThicknessDirection = ThicknessPanelDirection.Horizontal;
            }

        }
    }

    /// <summary>
    /// X/Y가 다른 패널이 메인 패널 주변의 실제 두께 보조판인지 확인한다.
    /// 치수 비교 자체에는 허용 오차를 두지 않고 소수점 6자리 정규화 값을
    /// 그대로 비교한다. 중심축 비교의 작은 오차는 DWG 좌표 반올림만 허용한다.
    /// </summary>
    private static bool HasMatchingMainPanelForThickness(
        PanelGroup candidate,
        double candidateHorizontal,
        double candidateVertical,
        IReadOnlyList<PanelGroup> panels,
        IReadOnlyDictionary<PanelGroup, (
            DimensionValueInfo Horizontal,
            DimensionValueInfo Vertical
        )> axisDimensions
    )
    {
        const double centerAlignmentTolerance = 1.0;

        bool horizontalThicknessPanel =
            candidateHorizontal > candidateVertical;

        foreach (PanelGroup host in panels)
        {
            if (ReferenceEquals(candidate, host) ||
                !axisDimensions.TryGetValue(
                    host,
                    out var hostDimensions))
            {
                continue;
            }

            double hostHorizontal = Math.Round(
                hostDimensions.Horizontal.Value,
                6,
                MidpointRounding.AwayFromZero
            );

            double hostVertical = Math.Round(
                hostDimensions.Vertical.Value,
                6,
                MidpointRounding.AwayFromZero
            );

            // 보조판보다 실제 외곽 면적이 큰 패널만 메인 후보로 사용한다.
            double candidateArea =
                candidate.BasePolyline.Width *
                candidate.BasePolyline.Height;

            double hostArea =
                host.BasePolyline.Width *
                host.BasePolyline.Height;

            if (hostArea <= candidateArea)
            {
                continue;
            }

            if (horizontalThicknessPanel)
            {
                // 위·아래 두께판: 메인과 가로 치수 및 X 중심축이 같고,
                // 메인의 세로 치수가 두께값보다 커야 한다.
                if (hostHorizontal == candidateHorizontal &&
                    hostVertical > candidateVertical &&
                    Math.Abs(
                        host.BasePolyline.CenterBoxX -
                        candidate.BasePolyline.CenterBoxX
                    ) <= centerAlignmentTolerance)
                {
                    return true;
                }
            }
            else
            {
                // 좌·우 두께판: 메인과 세로 치수 및 Y 중심축이 같고,
                // 메인의 가로 치수가 두께값보다 커야 한다.
                if (hostVertical == candidateVertical &&
                    hostHorizontal > candidateHorizontal &&
                    Math.Abs(
                        host.BasePolyline.CenterBoxY -
                        candidate.BasePolyline.CenterBoxY
                    ) <= centerAlignmentTolerance)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool TryGetPanelAxisDimensions(
        PanelGroup panel,
        out DimensionValueInfo? horizontalDimension,
        out DimensionValueInfo? verticalDimension
    )
    {
        List<DimensionValueInfo> dimensions =
            GetPanelDimensionValues(panel);

        horizontalDimension = dimensions
            .Where(x => x.Direction == DimensionDirection.Horizontal)
            .OrderByDescending(x => x.Value)
            .FirstOrDefault();

        verticalDimension = dimensions
            .Where(x => x.Direction == DimensionDirection.Vertical)
            .OrderByDescending(x => x.Value)
            .FirstOrDefault();

        return horizontalDimension != null &&
               verticalDimension != null;
    }

    private static bool IsWhiteChiguPolyline(
        EntityData entity
    )
    {
        bool isPolyline =
            entity.ObjectName == "LWPOLYLINE" ||
            entity.ObjectName == "POLYLINE2D";

        return
            string.Equals(
                entity.LayerName,
                "치구",
                StringComparison.OrdinalIgnoreCase
            ) &&
            isPolyline &&
            (entity.ColorIndex == 0 ||
             entity.ColorIndex == 7);
    }

    private static bool IsWhiteChiguCircle(
        EntityData entity
    )
    {
        return
            entity.Entity is Circle &&
            string.Equals(
                entity.LayerName,
                "치구",
                StringComparison.OrdinalIgnoreCase
            ) &&
            (entity.ColorIndex == 0 ||
             entity.ColorIndex == 7);
    }

    private static bool IsBoltHoleCircle(
        EntityData entity
    )
    {
        return
            entity.Entity is Circle &&
            string.Equals(
                entity.LayerName,
                "볼트 구멍",
                StringComparison.OrdinalIgnoreCase
            );
    }

    private static bool IsEntityInsideCircle(
        EntityData inner,
        EntityData outerCircleData,
        double tolerance = 0.001
    )
    {
        if (outerCircleData.Entity is not Circle outerCircle)
        {
            return false;
        }

        double centerX;
        double centerY;
        double innerRadius = 0.0;

        if (inner.Entity is Circle innerCircle)
        {
            centerX = innerCircle.Center.X;
            centerY = innerCircle.Center.Y;
            innerRadius = innerCircle.Radius;
        }
        else if (inner.HasBoundingBox)
        {
            centerX = (inner.MinX + inner.MaxX) / 2.0;
            centerY = (inner.MinY + inner.MaxY) / 2.0;

            double halfWidth = (inner.MaxX - inner.MinX) / 2.0;
            double halfHeight = (inner.MaxY - inner.MinY) / 2.0;

            // 사각 바운딩박스의 가장 먼 꼭짓점까지 포함되는지 검사한다.
            innerRadius = Math.Sqrt(
                halfWidth * halfWidth +
                halfHeight * halfHeight
            );
        }
        else
        {
            (double X, double Y)? point =
                GetRepresentativePoint(inner);

            if (!point.HasValue)
            {
                return false;
            }

            centerX = point.Value.X;
            centerY = point.Value.Y;
        }

        double dx = centerX - outerCircle.Center.X;
        double dy = centerY - outerCircle.Center.Y;
        double centerDistance = Math.Sqrt(dx * dx + dy * dy);

        return centerDistance + innerRadius <=
               outerCircle.Radius + tolerance;
    }

    /// <summary>
    /// 사각형 안에 중첩되어 있어도 독립 패널로 분리할 16꼭짓점 외곽인지 확인한다.
    /// 치구 레이어의 ACI 0/7 닫힌 LWPOLYLINE과 POLYLINE2D를 모두 허용한다.
    /// </summary>
    private static bool IsVertex16PanelBase(
        EntityData entity
    )
    {
        return
            IsWhiteChiguPolyline(entity) &&
            entity.IsClosed &&
            entity.Vertices.Count == 16;
    }

    /// <summary>
    /// 객체의 바운딩박스가 패널 검색 범위와 조금이라도 겹치면 포함한다.
    /// 따라서 기준 폴리선 내부 객체뿐 아니라 외곽에서 12 이내 객체도 포함된다.
    /// </summary>
    private static bool IsEntityInsideOrTouchingBounds(
        EntityData entity,
        double minX,
        double minY,
        double maxX,
        double maxY
    )
    {
        if (entity.HasBoundingBox)
        {
            return
                entity.MaxX >= minX &&
                entity.MinX <= maxX &&
                entity.MaxY >= minY &&
                entity.MinY <= maxY;
        }

        // 바운딩박스가 없는 객체는 대표 좌표가 범위 안인지 확인한다.
        (double X, double Y)? point =
            GetRepresentativePoint(entity);

        if (point == null)
        {
            return false;
        }

        return
            point.Value.X >= minX &&
            point.Value.X <= maxX &&
            point.Value.Y >= minY &&
            point.Value.Y <= maxY;
    }

    private static (double X, double Y)? GetRepresentativePoint(
        EntityData entity
    )
    {
        return entity.ObjectName switch
        {
            "CIRCLE" or "ARC" =>
                (entity.CenterX, entity.CenterY),

            "TEXT" or "MTEXT" or "INSERT" =>
                (entity.InsertX, entity.InsertY),

            "LINE" =>
                ((entity.StartX + entity.EndX) / 2.0,
                 (entity.StartY + entity.EndY) / 2.0),

            "DIMENSION" =>
                (entity.TextPositionX, entity.TextPositionY),

            _ => null
        };
    }



    private static void SavePanelGroupReport(
        IReadOnlyList<PanelGroup> panelGroups,
        string outputPath
    )
    {
        using StreamWriter writer = new(
            outputPath,
            false
        );

        writer.WriteLine($"찾은 패널 수: {panelGroups.Count}");
        writer.WriteLine(
            "기준: 흰색 치구 POLYLINE, 흰색 치구 CIRCLE 또는 내부에 볼트 구멍이 있는 CIRCLE"
        );
        writer.WriteLine("포함 범위: 기준 외곽 바운딩박스 사방 30");
        writer.WriteLine();

        foreach (PanelGroup panel in panelGroups)
        {
            writer.WriteLine($"[패널 {panel.Number}]");
            writer.WriteLine(
                $"기준 Handle={panel.BasePolyline.Handle}, " +
                $"Type={panel.BasePolyline.ObjectName}, " +
                $"Layer={panel.BasePolyline.LayerName}, " +
                $"ColorIndex={panel.BasePolyline.ColorIndex}"
            );
            writer.WriteLine(
                "기준 Bounds=" +
                $"({panel.BasePolyline.MinX:F6}, {panel.BasePolyline.MinY:F6}) ~ " +
                $"({panel.BasePolyline.MaxX:F6}, {panel.BasePolyline.MaxY:F6})"
            );
            writer.WriteLine(
                "검색 Bounds=" +
                $"({panel.SearchMinX:F6}, {panel.SearchMinY:F6}) ~ " +
                $"({panel.SearchMaxX:F6}, {panel.SearchMaxY:F6})"
            );
            writer.WriteLine($"묶인 객체 수={panel.Entities.Count}");
            writer.WriteLine(
                $"두께 패널={panel.IsThicknessPanel}, " +
                $"방향={panel.ThicknessDirection}, " +
                $"가로세로비={panel.AspectRatio:F3}"
            );

            foreach (EntityData entity in panel.Entities)
            {
                writer.WriteLine(
                    $"  Handle={entity.Handle}, " +
                    $"Type={entity.ObjectName}, " +
                    $"Layer={entity.LayerName}, " +
                    $"ColorIndex={entity.ColorIndex}"
                );
            }

            writer.WriteLine();
        }
    }


    /// <summary>
    /// 일반 패널 중 가로·세로 치수를 모두 가진 가장 큰 닫힌 패널을 기준으로 읽고,
    /// 두께 패널이 존재하면 그 패널의 짧은 방향 치수를 두께값으로 읽는다.
    /// </summary>
    private static CurrentDimensionValues ReadCurrentDimensionValues(
        IReadOnlyList<PanelGroup> panelGroups
    )
    {
        var sourceCandidate = panelGroups
            .Where(x => !x.IsThicknessPanel)
            .Where(x => x.BasePolyline.IsClosed)
            .Select(panel => new
            {
                Panel = panel,
                Dimensions = GetPanelDimensionValues(panel)
            })
            .Select(candidate => new
            {
                candidate.Panel,
                WidthDimension = candidate.Dimensions
                    .Where(x => x.Direction == DimensionDirection.Horizontal)
                    .OrderByDescending(x => x.Value)
                    .FirstOrDefault(),
                HeightDimension = candidate.Dimensions
                    .Where(x => x.Direction == DimensionDirection.Vertical)
                    .OrderByDescending(x => x.Value)
                    .FirstOrDefault()
            })
            .Where(candidate =>
                candidate.WidthDimension != null &&
                candidate.HeightDimension != null
            )
            .OrderByDescending(candidate =>
                candidate.Panel.BasePolyline.Width *
                candidate.Panel.BasePolyline.Height
            )
            .FirstOrDefault();

        if (sourceCandidate == null)
        {
            throw new Exception(
                "가로·세로 치수를 모두 포함한 기준 패널을 찾지 못했습니다."
            );
        }

        PanelGroup sourcePanel = sourceCandidate.Panel;
        DimensionValueInfo widthDimension =
            sourceCandidate.WidthDimension!;
        DimensionValueInfo heightDimension =
            sourceCandidate.HeightDimension!;


        double? thickness = null;
        PanelGroup? thicknessSourcePanel = null;
        DimensionValueInfo? thicknessDimension = null;

        foreach (PanelGroup panel in panelGroups
            .Where(x => x.IsThicknessPanel))
        {
            DimensionValueInfo? candidate =
                GetThicknessPanelDimension(panel);

            if (candidate == null)
            {
                continue;
            }

            // 두께 패널이 여러 개면 짧은 방향 치수 중 가장 큰 값을 사용한다.
            if (!thickness.HasValue || candidate.Value > thickness.Value)
            {
                thickness = candidate.Value;
                thicknessSourcePanel = panel;
                thicknessDimension = candidate;
            }
        }

        return new CurrentDimensionValues
        {
            Width = widthDimension.Value,
            Height = heightDimension.Value,
            Thickness = thickness,
            SourcePanel = sourcePanel,
            WidthDimension = widthDimension,
            HeightDimension = heightDimension,
            ThicknessPanel = thicknessSourcePanel,
            ThicknessDimension = thicknessDimension
        };
    }

    private static DimensionValueInfo? GetThicknessPanelDimension(
        PanelGroup panel
    )
    {
        DimensionDirection shortDirection =
            panel.ThicknessDirection switch
            {
                ThicknessPanelDirection.Horizontal =>
                    DimensionDirection.Vertical,

                ThicknessPanelDirection.Vertical =>
                    DimensionDirection.Horizontal,

                _ => DimensionDirection.Unknown
            };

        if (shortDirection == DimensionDirection.Unknown)
        {
            return null;
        }

        // 두께값은 외곽 폴리선 크기나 +15 보정으로 추정하지 않고,
        // 치수 기반 분류에서 결정된 짧은 축의 실제 치수값을 사용한다.
        return GetPanelDimensionValues(panel)
            .Where(x => x.Direction == shortDirection)
            .OrderByDescending(x => x.Value)
            .FirstOrDefault();
    }

    private static List<DimensionValueInfo> GetPanelDimensionValues(
        PanelGroup panel
    )
    {
        List<DimensionValueInfo> result = new();

        foreach (EntityData entity in panel.Entities)
        {
            if (entity.Entity is not Dimension dimension)
            {
                continue;
            }

            if (!TryReadDimensionValue(entity, dimension, out double value))
            {
                continue;
            }

            DimensionDirection direction = GetDimensionDirection(entity);

            if (direction == DimensionDirection.Unknown)
            {
                continue;
            }

            result.Add(new DimensionValueInfo
            {
                Dimension = entity,
                Value = value,
                Direction = direction
            });
        }

        return result;
    }

    /// <summary>
    /// 사용자 치수 문자에 숫자가 직접 들어 있으면 그 값을 우선 사용한다.
    /// 문자가 비어 있거나 &lt;&gt;이면 ACadSharp의 Measurement 속성을 읽고,
    /// 지원되지 않으면 정렬 치수의 두 측정점 거리를 사용한다.
    /// </summary>
    private static bool TryReadDimensionValue(
        EntityData data,
        Dimension dimension,
        out double value
    )
    {
        value = 0.0;

        if (TryParseNumericDimensionText(data.TextValue, out value))
        {
            return value > 0.0 && double.IsFinite(value);
        }

        try
        {
            object? measurement = dimension
                .GetType()
                .GetProperty("Measurement")?
                .GetValue(dimension);

            if (measurement != null)
            {
                double measuredValue = Convert.ToDouble(
                    measurement,
                    CultureInfo.InvariantCulture
                );

                if (measuredValue > 0.0 && double.IsFinite(measuredValue))
                {
                    value = measuredValue;
                    return true;
                }
            }
        }
        catch
        {
            // 현재 ACadSharp 버전에서 Measurement를 지원하지 않으면 아래 거리값 사용
        }

        if (dimension is DimensionAligned)
        {
            double dx = data.SecondPointX - data.FirstPointX;
            double dy = data.SecondPointY - data.FirstPointY;
            double distance = Math.Sqrt(dx * dx + dy * dy);

            if (distance > 0.0 && double.IsFinite(distance))
            {
                value = distance;
                return true;
            }
        }

        return false;
    }

    private static bool TryParseNumericDimensionText(
        string text,
        out double value
    )
    {
        value = 0.0;

        if (string.IsNullOrWhiteSpace(text) ||
            text.Trim() == "<>")
        {
            return false;
        }

        Match match = Regex.Match(
            text,
            @"[-+]?\d+(?:[.,]\d+)?"
        );

        if (!match.Success)
        {
            return false;
        }

        string normalized = match.Value.Replace(',', '.');

        return double.TryParse(
            normalized,
            NumberStyles.Float,
            CultureInfo.InvariantCulture,
            out value
        );
    }

    private static DimensionDirection GetDimensionDirection(
        EntityData dimension
    )
    {
        double dx = Math.Abs(
            dimension.SecondPointX - dimension.FirstPointX
        );

        double dy = Math.Abs(
            dimension.SecondPointY - dimension.FirstPointY
        );

        const double tolerance = 0.000001;

        if (dx <= tolerance && dy <= tolerance)
        {
            return DimensionDirection.Unknown;
        }

        return dx >= dy
            ? DimensionDirection.Horizontal
            : DimensionDirection.Vertical;
    }

    private static ResizeInput? ShowResizeInputDialog(
        CurrentDimensionValues current
    )
    {
        using Form form = new()
        {
            Text = "수정할 크기 입력",
            Width = 420,
            Height = 350,
            StartPosition = FormStartPosition.CenterScreen,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false
        };

        Label currentLabel = new()
        {
            Left = 25,
            Top = 20,
            Width = 360,
            Height = 42,
            Text = current.Thickness.HasValue
                ? $"현재 치수: {current.Width:0.###} x {current.Height:0.###} x {current.Thickness.Value:0.###}"
                : $"현재 치수: {current.Width:0.###} x {current.Height:0.###} x 두께 패널 없음"
        };

        Label widthLabel = new()
        {
            Left = 25,
            Top = 85,
            Width = 110,
            Text = "목표 X(가로)"
        };

        NumericUpDown widthInput = CreateSizeInput(
            150,
            80,
            current.Width
        );

        Label heightLabel = new()
        {
            Left = 25,
            Top = 130,
            Width = 110,
            Text = "목표 Y(세로)"
        };

        NumericUpDown heightInput = CreateSizeInput(
            150,
            125,
            current.Height
        );

        Label thicknessLabel = new()
        {
            Left = 25,
            Top = 175,
            Width = 110,
            Text = "목표 높이(두께)"
        };

        NumericUpDown thicknessInput = CreateSizeInput(
            150,
            170,
            current.Thickness ?? 0.001
        );

        if (!current.Thickness.HasValue)
        {
            thicknessInput.Enabled = false;
            thicknessLabel.Text = "두께 패널 없음";
        }

        Button okButton = new()
        {
            Left = 170,
            Top = 245,
            Width = 90,
            Height = 34,
            Text = "확인",
            DialogResult = DialogResult.OK
        };

        Button cancelButton = new()
        {
            Left = 270,
            Top = 245,
            Width = 90,
            Height = 34,
            Text = "취소",
            DialogResult = DialogResult.Cancel
        };

        form.Controls.AddRange(
        [
            currentLabel,
            widthLabel,
            widthInput,
            heightLabel,
            heightInput,
            thicknessLabel,
            thicknessInput,
            okButton,
            cancelButton
        ]);

        form.AcceptButton = okButton;
        form.CancelButton = cancelButton;

        if (form.ShowDialog() != DialogResult.OK)
        {
            return null;
        }

        return new ResizeInput
        {
            TargetWidth = (double)widthInput.Value,
            TargetHeight = (double)heightInput.Value,
            TargetThickness = current.Thickness.HasValue
                ? (double)thicknessInput.Value
                : null
        };
    }

    private static NumericUpDown CreateSizeInput(
        int left,
        int top,
        double currentValue
    )
    {
        decimal safeValue = (decimal)Math.Clamp(
            currentValue,
            0.001,
            1000000.0
        );

        return new NumericUpDown
        {
            Left = left,
            Top = top,
            Width = 210,
            DecimalPlaces = 3,
            Minimum = 0.001m,
            Maximum = 1000000m,
            Increment = 1m,
            Value = safeValue
        };
    }



    private sealed class BoltHoleCircleGroup
    {
        public required List<EntityData> Circles { get; init; }

        public double CenterX => Circles[0].CenterX;
        public double CenterY => Circles[0].CenterY;
        public int CircleCount => Circles.Count;
    }

    /// <summary>
    /// 한 패널의 같은 Y축 줄에 중심이 같은 볼트 구멍 그룹이 정확히 4개 있을 때 처리한다.
    /// 중심당 원이 2개인 2·2·2·2 형식은 목표 가로 120을 기준으로,
    /// 중심당 원이 3개인 3·3·3·3 형식은 목표 가로 140을 기준으로 처리한다.
    /// 기준 이하이면 바깥 2그룹, 기준 초과이면 중심에 가까운 2그룹을
    /// 삭제 후보로 모은다. 후보가 하나 이상이면 확인창을 한 번 표시하고,
    /// 사용자가 '예'를 선택한 경우에만 실제 삭제한다.
    /// </summary>
    private static void SelectBoltHolePairsByTargetWidth(
        DrawingData drawingData,
        IReadOnlyList<PanelGroup> panelGroups,
        double targetWidth,
        double centerTolerance = 0.001,
        double yTolerance = 0.001
    )
    {
        List<(PanelGroup Panel, BoltHoleCircleGroup Group)>
            deletionCandidates = new();

        HashSet<string> candidateGroupKeys = new(
            StringComparer.OrdinalIgnoreCase
        );

        foreach (PanelGroup panel in panelGroups)
        {
            List<EntityData> boltCircles = panel.Entities
                .Where(entity =>
                    string.Equals(
                        entity.LayerName,
                        "볼트 구멍",
                        StringComparison.OrdinalIgnoreCase
                    ))
                .Where(entity => entity.Entity is Circle)
                .GroupBy(entity => entity.Handle)
                .Select(group => group.First())
                .ToList();

            if (boltCircles.Count < 8)
            {
                continue;
            }

            List<BoltHoleCircleGroup> centerGroups =
                BuildBoltHoleCenterGroups(
                    boltCircles,
                    centerTolerance
                )
                .Where(group =>
                    group.CircleCount == 2 ||
                    group.CircleCount == 3)
                .ToList();

            if (centerGroups.Count < 4)
            {
                continue;
            }

            List<List<BoltHoleCircleGroup>> yRows = new();

            foreach (BoltHoleCircleGroup group in centerGroups
                .OrderBy(item => item.CenterY)
                .ThenBy(item => item.CenterX))
            {
                List<BoltHoleCircleGroup>? matchingRow =
                    yRows.FirstOrDefault(row =>
                        Math.Abs(row[0].CenterY - group.CenterY)
                            <= yTolerance
                    );

                if (matchingRow == null)
                {
                    matchingRow = new List<BoltHoleCircleGroup>();
                    yRows.Add(matchingRow);
                }

                matchingRow.Add(group);
            }

            DimensionBounds panelBounds =
                GetCurrentBounds(panel.BasePolyline.Entity);

            double panelCenterX =
                (panelBounds.MinX + panelBounds.MaxX) / 2.0;

            foreach (List<BoltHoleCircleGroup> row in yRows
                .Where(row => row.Count == 4))
            {
                bool isTwoCirclePattern =
                    row.All(group => group.CircleCount == 2);

                bool isThreeCirclePattern =
                    row.All(group => group.CircleCount == 3);

                if (!isTwoCirclePattern &&
                    !isThreeCirclePattern)
                {
                    continue;
                }

                double widthThreshold =
                    isThreeCirclePattern
                        ? 140.0
                        : 120.0;

                List<BoltHoleCircleGroup> orderedByCenterDistance = row
                    .OrderBy(group =>
                        Math.Abs(group.CenterX - panelCenterX))
                    .ToList();

                List<BoltHoleCircleGroup> groupsToDelete =
                    targetWidth <= widthThreshold
                        ? orderedByCenterDistance
                            .Skip(2)
                            .Take(2)
                            .ToList()
                        : orderedByCenterDistance
                            .Take(2)
                            .ToList();


                foreach (BoltHoleCircleGroup group in groupsToDelete)
                {
                    string groupKey = string.Join(
                        "|",
                        group.Circles
                            .Select(circle => circle.Handle)
                            .OrderBy(handle => handle,
                                StringComparer.OrdinalIgnoreCase)
                    );

                    if (candidateGroupKeys.Add(groupKey))
                    {
                        deletionCandidates.Add((panel, group));
                    }
                }
            }
        }

        if (deletionCandidates.Count == 0)
        {
            return;
        }

        int candidateCircleCount = deletionCandidates
            .SelectMany(candidate => candidate.Group.Circles)
            .Select(circle => circle.Handle)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

        string panelNumbers = string.Join(
            ", ",
            deletionCandidates
                .Select(candidate => candidate.Panel.Number)
                .Distinct()
                .OrderBy(number => number)
        );

        DialogResult deleteResult = MessageBox.Show(
            "일자로 배치된 볼트 구멍 중 기존 크기 규칙에 따른 " +
            "삭제 후보가 발견되었습니다.\n\n" +
            $"대상 패널: {panelNumbers}\n" +
            $"삭제 후보: {deletionCandidates.Count}쌍 " +
            $"(원 {candidateCircleCount}개)\n" +
            $"목표 가로: {targetWidth:0.###}\n\n" +
            "삭제하시겠습니까?\n\n" +
            "예: 후보 볼트 구멍 삭제\n" +
            "아니요: 삭제하지 않고 그대로 유지",
            "볼트 구멍 삭제 확인",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2
        );

        if (deleteResult != DialogResult.Yes)
        {
            return;
        }

        HashSet<string> deletedCircleHandles = new(
            StringComparer.OrdinalIgnoreCase
        );

        foreach (var candidate in deletionCandidates)
        {
            foreach (EntityData circleData in candidate.Group.Circles)
            {
                if (!deletedCircleHandles.Add(circleData.Handle))
                {
                    continue;
                }

                RemoveEntityFromDrawing(
                    drawingData,
                    circleData
                );

                // 혹시 같은 원이 다른 패널 구성원에도 들어 있으면
                // 모든 패널 목록에서 함께 제거한다.
                foreach (PanelGroup targetPanel in panelGroups)
                {
                    targetPanel.Entities.RemoveAll(entity =>
                        string.Equals(
                            entity.Handle,
                            circleData.Handle,
                            StringComparison.OrdinalIgnoreCase
                        )
                    );
                }
            }
        }

    }

    private static List<BoltHoleCircleGroup> BuildBoltHoleCenterGroups(
        IReadOnlyList<EntityData> circles,
        double centerTolerance
    )
    {
        List<BoltHoleCircleGroup> result = new();
        HashSet<string> usedHandles = new(
            StringComparer.OrdinalIgnoreCase
        );

        foreach (EntityData seed in circles)
        {
            if (usedHandles.Contains(seed.Handle))
            {
                continue;
            }

            List<EntityData> sameCenter = circles
                .Where(candidate =>
                    !usedHandles.Contains(candidate.Handle))
                .Where(candidate =>
                    Math.Abs(candidate.CenterX - seed.CenterX)
                        <= centerTolerance &&
                    Math.Abs(candidate.CenterY - seed.CenterY)
                        <= centerTolerance)
                .OrderByDescending(candidate => candidate.Radius)
                .ToList();

            List<EntityData> distinctRadiusCircles = new();

            foreach (EntityData candidate in sameCenter)
            {
                bool duplicateRadius =
                    distinctRadiusCircles.Any(existing =>
                        Math.Abs(existing.Radius - candidate.Radius)
                            <= 0.000001
                    );

                if (!duplicateRadius)
                {
                    distinctRadiusCircles.Add(candidate);
                }
            }

            if (distinctRadiusCircles.Count < 2)
            {
                continue;
            }

            foreach (EntityData item in sameCenter)
            {
                usedHandles.Add(item.Handle);
            }

            result.Add(new BoltHoleCircleGroup
            {
                Circles = distinctRadiusCircles
            });
        }

        return result;
    }

    private static void RemoveEntityFromDrawing(
        DrawingData drawingData,
        EntityData entityData
    )
    {
        Entity entity = entityData.Entity;

        if (drawingData.Document.Entities.Contains(entity))
        {
            drawingData.Document.Entities.Remove(entity);
        }
        else
        {
            foreach (var blockRecord in drawingData.Document.BlockRecords)
            {
                if (!blockRecord.Entities.Contains(entity))
                {
                    continue;
                }

                blockRecord.Entities.Remove(entity);
                break;
            }
        }

        drawingData.Entities.RemoveAll(item =>
            string.Equals(
                item.Handle,
                entityData.Handle,
                StringComparison.OrdinalIgnoreCase
            )
        );
    }


    /// <summary>
    /// 목표 높이가 35 이하일 때 두께 패널 묶음을 DWG에서 삭제한다.
    /// 패널 기준 폴리선뿐 아니라 빨간 박스, 치수 및 묶인 모든 객체를 제거하며,
    /// 삭제된 패널은 이후 크기 변경과 재배치 목록에서도 제외한다.
    /// </summary>
    private static void RemoveThicknessPanelGroups(
        DrawingData drawingData,
        List<PanelGroup> panelGroups
    )
    {
        // FindPanelGroups에서 최초 확정된 두께 패널만 삭제한다.
        // 여기서 비율을 다시 계산하면 일반 패널이 두께 패널로 뒤집힐 수 있다.
        List<PanelGroup> thicknessPanels = panelGroups
            .Where(panel => panel.IsThicknessPanel)
            .ToList();

        if (thicknessPanels.Count == 0)
        {
            return;
        }

        HashSet<Entity> entitiesToRemove = thicknessPanels
            .SelectMany(panel => panel.Entities
                .Append(panel.BasePolyline))
            .Select(data => data.Entity)
            .ToHashSet();

        foreach (Entity entity in entitiesToRemove)
        {
            if (drawingData.Document.Entities.Contains(entity))
            {
                drawingData.Document.Entities.Remove(entity);
                continue;
            }

            foreach (var blockRecord in drawingData.Document.BlockRecords)
            {
                if (blockRecord.Entities.Contains(entity))
                {
                    blockRecord.Entities.Remove(entity);
                    break;
                }
            }
        }

        drawingData.Entities.RemoveAll(data =>
            entitiesToRemove.Contains(data.Entity));

        HashSet<PanelGroup> removedPanels =
            thicknessPanels.ToHashSet();

        panelGroups.RemoveAll(panel =>
            removedPanels.Contains(panel));

        // 삭제 후 남은 일반 패널 번호를 왼쪽부터 다시 지정한다.
        List<PanelGroup> ordered = panelGroups
            .OrderBy(panel =>
                GetCurrentBounds(panel.BasePolyline.Entity).MinX)
            .ThenBy(panel =>
                GetCurrentBounds(panel.BasePolyline.Entity).MinY)
            .ToList();

        panelGroups.Clear();
        panelGroups.AddRange(ordered);

        for (int index = 0; index < panelGroups.Count; index++)
        {
            panelGroups[index].Number = index + 1;
        }
    }

    /// <summary>
    /// 모든 패널을 중심 기준으로 수정한다.
    /// 일반 패널은 X/Y 변화량을 사용하고, 두께 패널은 긴 방향과 짧은 방향을 구분한다.
    /// "볼트 구멍" 레이어 객체는 크기와 위치를 모두 유지한다.
    /// </summary>
    private static void ApplyPanelResize(
        DrawingData drawingData,
        IReadOnlyList<PanelGroup> panelGroups,
        CurrentDimensionValues current,
        ResizeInput input
    )
    {
        double widthDelta = input.TargetWidth - current.Width;
        double heightDelta = input.TargetHeight - current.Height;

        Dictionary<PanelGroup, double?> panelCurrentThicknesses =
            panelGroups
                .Where(panel => panel.IsThicknessPanel)
                .ToDictionary(
                    panel => panel,
                    panel => GetThicknessPanelDimension(panel)?.Value
                );


        HashSet<string> processedHandles = new();

        // 모든 패널의 일반 크기 변경과 모서리 구멍 변경을 먼저 끝낸다.
        foreach (PanelGroup panel in panelGroups.OrderBy(x => x.Number))
        {
            // 원형 패널 기준 원은 아래의 전용 계산식으로 수정한다.
            // 폴리선 전용 ResizeSinglePanel에 넘기면 예외가 발생한다.
            if (panel.BasePolyline.Entity is Circle)
            {
                continue;
            }

            double panelWidthDelta;
            double panelHeightDelta;
            double dimensionWidthDelta;
            double dimensionHeightDelta;

            double panelThicknessDelta = 0.0;
            double requestedThicknessDelta = 0.0;
            double? panelCurrentThickness = null;

            if (panel.IsThicknessPanel && input.TargetThickness.HasValue)
            {
                panelCurrentThickness =
                    panelCurrentThicknesses.TryGetValue(
                        panel,
                        out double? ownThickness)
                            ? ownThickness
                            : null;

                // 개별 치수를 읽지 못한 패널만 전체 현재 두께를 예비값으로 사용한다.
                panelCurrentThickness ??= current.Thickness;

                if (panelCurrentThickness.HasValue)
                {
                    requestedThicknessDelta =
                        input.TargetThickness.Value -
                        panelCurrentThickness.Value;

                    panelThicknessDelta = requestedThicknessDelta;
                }
            }

            if (!panel.IsThicknessPanel)
            {
                panelWidthDelta = widthDelta;
                panelHeightDelta = heightDelta;
                dimensionWidthDelta = widthDelta;
                dimensionHeightDelta = heightDelta;
            }
            else if (panel.ThicknessDirection == ThicknessPanelDirection.Horizontal)
            {
                panelWidthDelta = widthDelta;
                panelHeightDelta = panelThicknessDelta;
                dimensionWidthDelta = widthDelta;
                dimensionHeightDelta = requestedThicknessDelta;

                panelHeightDelta = GetSafeThicknessGeometryDelta(
                    panel.BasePolyline.Height,
                    panelHeightDelta,
                    panelCurrentThickness,
                    input.TargetThickness
                );
            }
            else if (panel.ThicknessDirection == ThicknessPanelDirection.Vertical)
            {
                panelWidthDelta = panelThicknessDelta;
                panelHeightDelta = heightDelta;
                dimensionWidthDelta = requestedThicknessDelta;
                dimensionHeightDelta = heightDelta;

                panelWidthDelta = GetSafeThicknessGeometryDelta(
                    panel.BasePolyline.Width,
                    panelWidthDelta,
                    panelCurrentThickness,
                    input.TargetThickness
                );
            }
            else
            {
                continue;
            }

            ResizeSinglePanel(
                panel,
                panelWidthDelta,
                panelHeightDelta,
                dimensionWidthDelta,
                dimensionHeightDelta,
                processedHandles
            );

        }

        // 원이 없고 바깥 사각형 안에 닫힌 4·8꼭짓점 도형이 있으면,
        // 두 도형의 가로/세로 크기 차이를 재생성 여유값으로 사용한다.
        // 재생성 크기 = 목표값 - 두 도형 크기 차이 - 4.5 - 4.5 - 0.5
        // 해당 패널이 없으면 재생성 크기 = 목표값 - 21
        (double vertex16TargetWidth, double vertex16TargetHeight) =
            GetVertex16TargetSize(
                panelGroups,
                input.TargetWidth,
                input.TargetHeight
            );


        RebuildVertex16PanelsFromPreviousPanels(
            drawingData,
            panelGroups,
            vertex16TargetWidth,
            vertex16TargetHeight
        );
    }

    /// <summary>
    /// 표시 치수 변화량을 실제 외곽에 그대로 적용하면 크기가 0 이하가 되는
    /// 특수 두께판은 현재 외곽/표시 치수 비율로 실제 외곽을 계산한다.
    /// 표시 치수 자체는 요청 변화량을 그대로 사용하므로 목표값을 유지한다.
    /// </summary>
    private static double GetSafeThicknessGeometryDelta(
        double currentGeometrySize,
        double requestedDelta,
        double? currentDimensionValue,
        double? targetDimensionValue
    )
    {
        const double minimumGeometrySize = 0.001;

        double additiveTarget = currentGeometrySize + requestedDelta;

        if (additiveTarget > minimumGeometrySize)
        {
            return requestedDelta;
        }

        if (!currentDimensionValue.HasValue ||
            !targetDimensionValue.HasValue ||
            currentDimensionValue.Value <= 0.0 ||
            targetDimensionValue.Value <= 0.0)
        {
            throw new Exception(
                "두께 패널의 목표 외곽 크기가 0 이하입니다. " +
                $"현재 외곽={currentGeometrySize:0.###}, " +
                $"변화량={requestedDelta:0.###}"
            );
        }

        double proportionalTarget =
            currentGeometrySize *
            targetDimensionValue.Value /
            currentDimensionValue.Value;

        if (!double.IsFinite(proportionalTarget) ||
            proportionalTarget <= minimumGeometrySize)
        {
            throw new Exception(
                "두께 패널의 비율 계산 결과가 0 이하입니다. " +
                $"현재 외곽={currentGeometrySize:0.###}, " +
                $"현재 치수={currentDimensionValue.Value:0.###}, " +
                $"목표 치수={targetDimensionValue.Value:0.###}"
            );
        }

        return proportionalTarget - currentGeometrySize;
    }

    /// <summary>
    /// 원형 기준 안에 볼트 구멍 레이어 원이 있는 경우를 찾는다.
    /// 동심 볼트 원이 여러 개면 기준 원 중심에 가장 가까운 원 하나만 연결한다.
    /// </summary>
    private static List<ChiguCircleBoltBinding>
        FindChiguCircleBoltBindings(
            IReadOnlyList<PanelGroup> panelGroups
        )
    {
        List<PanelGroup> circlePanels = panelGroups
            .Where(panel =>
                panel.BasePolyline.Entity is Circle)
            .ToList();

        List<ChiguCircleBoltBinding> result = new();

        foreach (PanelGroup circlePanel in circlePanels)
        {
            EntityData chiguCircleData =
                circlePanel.BasePolyline;

            Circle chiguCircle = (Circle)chiguCircleData.Entity;

            EntityData? boltHoleCircle = circlePanel.Entities
                .Where(entity => entity.Entity is Circle)
                .Where(entity => string.Equals(
                    entity.LayerName,
                    "볼트 구멍",
                    StringComparison.OrdinalIgnoreCase
                ))
                .Where(entity =>
                {
                    Circle boltCircle = (Circle)entity.Entity;

                    double dx =
                        boltCircle.Center.X - chiguCircle.Center.X;

                    double dy =
                        boltCircle.Center.Y - chiguCircle.Center.Y;

                    return dx * dx + dy * dy <=
                           chiguCircle.Radius * chiguCircle.Radius +
                           0.001;
                })
                .OrderBy(entity =>
                {
                    Circle boltCircle = (Circle)entity.Entity;

                    double dx =
                        boltCircle.Center.X - chiguCircle.Center.X;

                    double dy =
                        boltCircle.Center.Y - chiguCircle.Center.Y;

                    return dx * dx + dy * dy;
                })
                .FirstOrDefault();

            if (boltHoleCircle == null)
            {
                continue;
            }

            result.Add(new ChiguCircleBoltBinding
            {
                Panel = circlePanel,
                ChiguCircle = chiguCircleData,
                BoltHoleCircle = boltHoleCircle
            });
        }

        return result;
    }

    /// <summary>
    /// 볼트 구멍 중심으로 기존 흰색 치구 원을 다시 만든다.
    /// 원이 목표 가로·세로 중 작은 쪽을 넘지 않도록 작은 목표값을 사용한다.
    /// 지름 = 목표값 - 18 - 18 - 0.5 - 10 - 10
    /// </summary>
    private static void ResizeChiguCirclesAroundBoltHoles(
        IReadOnlyList<ChiguCircleBoltBinding> bindings,
        double targetWidth,
        double targetHeight
    )
    {
        double targetValue = Math.Min(
            targetWidth,
            targetHeight
        );

        double targetDiameter =
            targetValue -
            18.0 -
            18.0 -
            0.5 -
            10.0 -
            10.0;

        if (bindings.Count > 0 && targetDiameter <= 0.0)
        {
            throw new Exception(
                "볼트 구멍 중심 치구 원의 목표 지름이 0 이하입니다. " +
                $"Target={targetValue:0.###}, " +
                $"Diameter={targetDiameter:0.###}"
            );
        }

        foreach (ChiguCircleBoltBinding binding in bindings)
        {
            if (binding.ChiguCircle.Entity is not Circle chiguCircle ||
                binding.BoltHoleCircle.Entity is not Circle boltCircle)
            {
                continue;
            }

            DimensionBounds oldBounds =
                GetCurrentBounds(chiguCircle);

            chiguCircle.Center = new XYZ(
                boltCircle.Center.X,
                boltCircle.Center.Y,
                chiguCircle.Center.Z
            );

            chiguCircle.Radius = targetDiameter / 2.0;

            DimensionBounds newBounds =
                GetCurrentBounds(chiguCircle);

            // 원형 패널에 포함된 가로/세로 치수도
            // 원의 새 외곽에 맞춰 함께 수정한다.
            foreach (DimensionAligned dimension in binding.Panel.Entities
                .Select(entity => entity.Entity)
                .OfType<DimensionAligned>()
                .Distinct())
            {
                ResizeDimensionByBounds(
                    dimension,
                    oldBounds,
                    newBounds
                );
            }

            // 이후 저장 전 검사와 후속 처리에서 수정된 값을 사용하도록
            // EntityData의 캐시 정보도 함께 갱신한다.
            binding.ChiguCircle.CenterX = chiguCircle.Center.X;
            binding.ChiguCircle.CenterY = chiguCircle.Center.Y;
            binding.ChiguCircle.CenterZ = chiguCircle.Center.Z;
            binding.ChiguCircle.Radius = chiguCircle.Radius;
            binding.ChiguCircle.Diameter = targetDiameter;

            ReadBoundingBox(
                binding.ChiguCircle,
                chiguCircle
            );
        }
    }

    private static void ResizeSinglePanel(
        PanelGroup panel,
        double widthDelta,
        double heightDelta,
        double dimensionWidthDelta,
        double dimensionHeightDelta,
        ISet<string> processedHandles
    )
    {
        EntityData basePolyline = panel.BasePolyline;

        DimensionBounds oldBounds = new(
            basePolyline.MinX,
            basePolyline.MinY,
            basePolyline.MaxX,
            basePolyline.MaxY
        );

        HashSet<string> resizableHoleHandles =
            FindResizableCornerHoleHandles(panel);

        int duplicateSkippedCount = 0;
        int fixedBoltHoleCount = 0;
        int dimensionCount = 0;
        int cornerHoleCount = 0;
        int redBlockCount = 0;
        int innerRectangleCount = 0;
        int movedEntityCount = 0;


        DimensionBounds newBounds = new(
            oldBounds.MinX - widthDelta / 2.0,
            oldBounds.MinY - heightDelta / 2.0,
            oldBounds.MaxX + widthDelta / 2.0,
            oldBounds.MaxY + heightDelta / 2.0
        );

        DimensionBounds newDimensionBounds = new(
            oldBounds.MinX - dimensionWidthDelta / 2.0,
            oldBounds.MinY - dimensionHeightDelta / 2.0,
            oldBounds.MaxX + dimensionWidthDelta / 2.0,
            oldBounds.MaxY + dimensionHeightDelta / 2.0
        );

        ResizePolylineFromCenter(
            basePolyline,
            widthDelta,
            heightDelta
        );

        processedHandles.Add(basePolyline.Handle);

        foreach (EntityData entity in panel.Entities)
        {
            if (ReferenceEquals(entity, basePolyline))
            {
                continue;
            }

            if (!processedHandles.Add(entity.Handle))
            {
                duplicateSkippedCount++;
                continue;
            }

            if (string.Equals(
                    entity.LayerName,
                    "볼트 구멍",
                    StringComparison.OrdinalIgnoreCase))
            {
                fixedBoltHoleCount++;
                continue;
            }

            if (entity.Entity is DimensionAligned dimension)
            {
                dimensionCount++;
                ResizeDimensionByBounds(
                    dimension,
                    oldBounds,
                    newDimensionBounds
                );

                continue;
            }

            if (resizableHoleHandles.Contains(entity.Handle) &&
                entity.Entity is Circle holeCircle)
            {
                cornerHoleCount++;
                ResizeAndMoveCornerHole(
                    entity,
                    holeCircle,
                    basePolyline,
                    widthDelta,
                    heightDelta
                );

                continue;
            }

            // 두께 패널 안의 빨간 사각형은 판 방향에 맞춰 처리한다.
            // 가로형: 빨간 박스의 세로 크기를 두께 변화량만큼 변경하고 X축으로 이동한다.
            // 세로형: 빨간 박스의 가로 크기를 두께 변화량만큼 변경하고 Y축으로 이동한다.
            if (IsThicknessPanelRedBlock(panel, entity))
            {
                redBlockCount++;

                if (panel.ThicknessDirection == ThicknessPanelDirection.Horizontal)
                {
                    ResizePolylineFromCenter(
                        entity,
                        0.0,
                        heightDelta
                    );

                    double redBlockMoveX = GetDirectionalMove(
                        entity.CenterBoxX,
                        basePolyline.CenterBoxX,
                        widthDelta
                    );

                    MoveEntity(
                        entity.Entity,
                        redBlockMoveX,
                        0.0
                    );
                }
                else
                {
                    ResizePolylineFromCenter(
                        entity,
                        widthDelta,
                        0.0
                    );

                    double redBlockMoveY = GetDirectionalMove(
                        entity.CenterBoxY,
                        basePolyline.CenterBoxY,
                        heightDelta
                    );

                    MoveEntity(
                        entity.Entity,
                        0.0,
                        redBlockMoveY
                    );
                }

                continue;
            }

            if (IsInnerWhitePolylineUpTo8Vertices(panel, entity))
            {
                innerRectangleCount++;
                ResizePolylineFromCenter(
                    entity,
                    widthDelta,
                    heightDelta
                );

                continue;
            }

            double moveX = GetDirectionalMove(
                GetEntityCenterX(entity),
                basePolyline.CenterBoxX,
                widthDelta
            );

            double moveY = GetDirectionalMove(
                GetEntityCenterY(entity),
                basePolyline.CenterBoxY,
                heightDelta
            );

            MoveEntity(
                entity.Entity,
                moveX,
                moveY
            );
            movedEntityCount++;
        }

    }

    /// <summary>
    /// 16꼭짓점 패널의 재생성 목표 크기를 계산한다.
    ///
    /// 조건에 맞는 기준 패널:
    /// - 원(CIRCLE)이 하나도 없음
    /// - 치수와 텍스트 개수는 무관
    /// - 바깥 기준은 닫힌 4꼭짓점 사각형
    /// - 그 안에 완전히 포함된 닫힌 4·8꼭짓점 폴리선이 하나 이상 있음
    ///
    /// 기준 패널이 있으면:
    /// X = 목표 X - 바깥/안쪽 도형 가로 크기 차이 - 4.5 - 4.5 - 0.5
    /// Y = 목표 Y - 바깥/안쪽 도형 세로 크기 차이 - 4.5 - 4.5 - 0.5
    ///
    /// 기준 패널이 없으면:
    /// X = 목표 X - 21
    /// Y = 목표 Y - 21
    /// </summary>
    private static (double Width, double Height) GetVertex16TargetSize(
        IReadOnlyList<PanelGroup> panelGroups,
        double targetWidth,
        double targetHeight
    )
    {
        foreach (PanelGroup panel in panelGroups
            .Where(panel => !panel.IsThicknessPanel))
        {
            if (!IsClosedFourVertexRectangle(panel.BasePolyline))
            {
                continue;
            }

            // 16꼭짓점 크기 기준 패널의 일반 원 존재 여부만 확인한다.
            // 볼트 구멍 원은 패널 구성원으로 유지하되 이 검사에서는 제외한다.
            bool hasCircle = panel.Entities
                .Any(entity =>
                    entity.Entity is Circle &&
                    !string.Equals(
                        entity.LayerName,
                        "볼트 구멍",
                        StringComparison.OrdinalIgnoreCase
                    )
                );

            if (hasCircle)
            {
                continue;
            }

            EntityData? innerPolyline = panel.Entities
                .Where(entity =>
                    !ReferenceEquals(entity, panel.BasePolyline))
                .Where(IsClosedInnerPanelShape)
                .Where(entity => IsCompletelyInside(
                    entity,
                    panel.BasePolyline,
                    0.001
                ))
                .GroupBy(entity => entity.Handle)
                .Select(group => group.First())
                // 안쪽 후보가 여러 개면 바깥 사각형과 대응되는
                // 가장 큰 안쪽 도형을 기준으로 사용한다.
                .OrderByDescending(entity =>
                    entity.Width * entity.Height
                )
                .FirstOrDefault();

            if (innerPolyline == null)
            {
                continue;
            }

            DimensionBounds firstBounds =
                GetPolylineVertexBounds(panel.BasePolyline.Entity);

            DimensionBounds secondBounds =
                GetPolylineVertexBounds(innerPolyline.Entity);

            double firstWidth =
                firstBounds.MaxX - firstBounds.MinX;

            double firstHeight =
                firstBounds.MaxY - firstBounds.MinY;

            double secondWidth =
                secondBounds.MaxX - secondBounds.MinX;

            double secondHeight =
                secondBounds.MaxY - secondBounds.MinY;

            double widthDifference =
                Math.Abs(firstWidth - secondWidth);

            double heightDifference =
                Math.Abs(firstHeight - secondHeight);

            double calculatedWidth =
                targetWidth - widthDifference - 4.5-4.5-0.5;

            double calculatedHeight =
                targetHeight - heightDifference - 4.5-4.5-0.5;


            if (calculatedWidth <= 0.0 ||
                calculatedHeight <= 0.0)
            {
                throw new Exception(
                    "16꼭짓점 패널 기준 크기 계산 결과가 0 이하입니다. " +
                    $"Panel={panel.BasePolyline.Handle}, " +
                    $"Target={targetWidth}x{targetHeight}, " +
                    $"ShapeDifference={widthDifference}x{heightDifference}, " +
                    $"Calculated={calculatedWidth}x{calculatedHeight}"
                );
            }

            return (
                calculatedWidth,
                calculatedHeight
            );
        }

        double fallbackWidth = targetWidth - 18-18-4.5-4.5-0.5;
        double fallbackHeight = targetHeight - 18-18-4.5-4.5-0.5;


        if (fallbackWidth <= 0.0 ||
            fallbackHeight <= 0.0)
        {
            throw new Exception(
                "16꼭짓점 패널 기본 기준 크기 계산 결과가 0 이하입니다. " +
                $"Target={targetWidth}x{targetHeight}, " +
                $"Calculated={fallbackWidth}x{fallbackHeight}"
            );
        }

        return (
            fallbackWidth,
            fallbackHeight
        );
    }

    private static bool IsClosedFourVertexRectangle(
        EntityData entity
    )
    {
        return entity.Entity switch
        {
            LwPolyline polyline =>
                polyline.IsClosed &&
                polyline.Vertices.Count == 4,

            Polyline2D polyline =>
                polyline.IsClosed &&
                polyline.Vertices.Count == 4,

            _ => false
        };
    }

    /// <summary>
    /// 바깥 사각형 안의 내부 패널 형상으로 허용할 폴리선인지 확인한다.
    /// 현재 도면 규칙에 따라 닫힌 4꼭짓점 또는 8꼭짓점만 인정한다.
    /// </summary>
    private static bool IsClosedInnerPanelShape(
        EntityData entity
    )
    {
        return entity.Entity switch
        {
            LwPolyline polyline =>
                polyline.IsClosed &&
                (polyline.Vertices.Count == 4 ||
                 polyline.Vertices.Count == 8),

            Polyline2D polyline =>
                polyline.IsClosed &&
                (polyline.Vertices.Count == 4 ||
                 polyline.Vertices.Count == 8),

            _ => false
        };
    }

    private static void RebuildVertex16PanelsFromPreviousPanels(
        DrawingData drawingData,
        IReadOnlyList<PanelGroup> panelGroups,
        double targetWidth,
        double targetHeight
    )
    {
        List<PanelGroup> normalPanels = panelGroups
            .Where(panel => !panel.IsThicknessPanel)
            .ToList();

        // 기존에는 패널의 기준 외곽선(BasePolyline)이 16꼭짓점인 경우만
        // 재생성했다. 따라서 "바깥 사각형 -> 안쪽 사각형 -> 16꼭짓점 형상"
        // 구조에서는 안쪽 16꼭짓점 형상이 패널 구성원인데도 누락됐다.
        // 이제 각 일반 패널의 모든 구성원을 검사하여 내부에 들어 있는
        // 16꼭짓점 LWPOLYLINE도 같은 재생성 대상으로 포함한다.
        List<(PanelGroup Panel, EntityData Polyline)> specialPolylines = new();
        HashSet<string> specialPolylineHandles = new(
            StringComparer.OrdinalIgnoreCase
        );

        foreach (PanelGroup panel in normalPanels)
        {
            foreach (EntityData entity in panel.Entities)
            {
                if (entity.Entity is not LwPolyline polyline ||
                    !polyline.IsClosed ||
                    polyline.Vertices.Count != 16)
                {
                    continue;
                }

                if (!specialPolylineHandles.Add(entity.Handle))
                {
                    continue;
                }

                specialPolylines.Add((panel, entity));
            }
        }

        if (specialPolylines.Count == 0)
        {
            return;
        }


        // 어느 패널이든 치구 레이어 모서리 구멍이 있으면 반지름 기준으로 사용할 수 있다.
        // 발견된 모서리 구멍 중 가장 큰 현재 반지름을 사용한다.
        Circle? radiusSource = normalPanels
            .SelectMany(panel =>
            {
                HashSet<string> handles =
                    FindResizableCornerHoleHandles(panel);

                return panel.Entities
                    .Where(entity => handles.Contains(entity.Handle))
                    .Select(entity => entity.Entity)
                    .OfType<Circle>();
            })
            .OrderByDescending(circle => circle.Radius)
            .FirstOrDefault();

        if (radiusSource == null)
        {
            return;
        }


        foreach ((PanelGroup specialPanel, EntityData specialPolyline) in
                 specialPolylines)
        {
            string oldHandle = specialPolyline.Handle;
            RebuildVertex16PanelLikeOldFourthPanel(
                drawingData,
                specialPanel,
                specialPolyline,
                targetWidth,
                targetHeight,
                radiusSource.Radius
            );

        }
    }

    private static void RebuildVertex16PanelLikeOldFourthPanel(
        DrawingData drawingData,
        PanelGroup panel,
        EntityData vertex16PanelData,
        double targetWidth,
        double targetHeight,
        double holeRadius
    )
    {
        EntityData oldPanelData = vertex16PanelData;

        if (oldPanelData.Entity is not LwPolyline oldPolyline ||
            oldPolyline.Vertices.Count != 16)
        {
            return;
        }

        double smallRadius = holeRadius - 4.5;
        double cornerLength =
            holeRadius + smallRadius * 2.0;

        if (smallRadius <= 0.0)
        {
            throw new Exception(
                $"16꼭짓점 패널 수정에 사용할 구멍 반지름이 너무 작습니다. " +
                $"Panel={oldPanelData.Handle}, Radius={holeRadius}"
            );
        }

        // GetBoundingBox()는 벌지 호가 직선보다 바깥으로 튀어나온 지점까지
        // 패널의 끝으로 계산한다. 16꼭짓점 패널의 크기와 중심은 호 끝이
        // 아니라 좌우/상하 직선이 놓인 꼭짓점(사용자가 보는 빨간 선)을
        // 기준으로 해야 하므로 꼭짓점 좌표만 사용한다.
        DimensionBounds oldPanelBounds =
            GetPolylineVertexBounds(oldPolyline);

        // 16꼭짓점 패널의 재생성 외곽은 다른 패널을 참조하지 않는다.
        // GetVertex16TargetSize에서 계산한 목표 X/Y를 그대로 사용한다.
        if (targetWidth <= 0.0 || targetHeight <= 0.0)
        {
            throw new Exception(
                $"16꼭짓점 패널의 목표 크기가 잘못되었습니다. " +
                $"Panel={oldPanelData.Handle}, " +
                $"Target={targetWidth}x{targetHeight}"
            );
        }

        if (targetWidth <= cornerLength * 2.0 ||
            targetHeight <= cornerLength * 2.0)
        {
            MessageBox.Show(
                "16꼭짓점 패널을 수정할 공간이 부족하여\n" +
                "해당 패널은 수정하지 않고 계속 진행합니다.",
                "16꼭짓점 패널 경고",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning
            );

            // 경고 확인 후 해당 패널만 기존 형상으로 유지하고
            // 나머지 수정, 재배치 및 DWG 저장은 계속 진행한다.
            return;
        }

        double centerX =
            (oldPanelBounds.MinX + oldPanelBounds.MaxX) / 2.0;

        double centerY =
            (oldPanelBounds.MinY + oldPanelBounds.MaxY) / 2.0;

        double minX = centerX - targetWidth / 2.0;
        double maxX = centerX + targetWidth / 2.0;
        double minY = centerY - targetHeight / 2.0;
        double maxY = centerY + targetHeight / 2.0;

        const double quarterArcBulge =
            0.4142135623730950488;

        LwPolyline replacement = new()
        {
            IsClosed = true,
            Layer = oldPolyline.Layer,
            Color = oldPolyline.Color,
            LineType = oldPolyline.LineType,
            LineTypeScale = oldPolyline.LineTypeScale
        };

        AddVertex16PanelPoint(replacement, minX, minY + cornerLength, quarterArcBulge);
        AddVertex16PanelPoint(replacement, minX + smallRadius, minY + smallRadius + holeRadius, -quarterArcBulge);
        AddVertex16PanelPoint(replacement, minX + smallRadius + holeRadius, minY + smallRadius, quarterArcBulge);
        AddVertex16PanelPoint(replacement, minX + cornerLength, minY, 0.0);

        AddVertex16PanelPoint(replacement, maxX - cornerLength, minY, quarterArcBulge);
        AddVertex16PanelPoint(replacement, maxX - smallRadius - holeRadius, minY + smallRadius, -quarterArcBulge);
        AddVertex16PanelPoint(replacement, maxX - smallRadius, minY + smallRadius + holeRadius, quarterArcBulge);
        AddVertex16PanelPoint(replacement, maxX, minY + cornerLength, 0.0);

        AddVertex16PanelPoint(replacement, maxX, maxY - cornerLength, quarterArcBulge);
        AddVertex16PanelPoint(replacement, maxX - smallRadius, maxY - smallRadius - holeRadius, -quarterArcBulge);
        AddVertex16PanelPoint(replacement, maxX - smallRadius - holeRadius, maxY - smallRadius, quarterArcBulge);
        AddVertex16PanelPoint(replacement, maxX - cornerLength, maxY, 0.0);

        AddVertex16PanelPoint(replacement, minX + cornerLength, maxY, quarterArcBulge);
        AddVertex16PanelPoint(replacement, minX + smallRadius + holeRadius, maxY - smallRadius, -quarterArcBulge);
        AddVertex16PanelPoint(replacement, minX + smallRadius, maxY - smallRadius - holeRadius, quarterArcBulge);
        AddVertex16PanelPoint(replacement, minX, maxY - cornerLength, 0.0);

        CadDocument document = drawingData.Document;

        document.Entities.Remove(oldPolyline);
        drawingData.Entities.Remove(oldPanelData);
        document.Entities.Add(replacement);

        EntityData replacementData =
            CreateEntityData(replacement);

        drawingData.Entities.Add(replacementData);

        int memberIndex = panel.Entities.FindIndex(entity =>
            ReferenceEquals(entity, oldPanelData) ||
            ReferenceEquals(entity.Entity, oldPolyline)
        );

        if (memberIndex >= 0)
        {
            panel.Entities[memberIndex] = replacementData;
        }
        else
        {
            panel.Entities.Add(replacementData);
        }

        // 16꼭짓점 형상이 패널의 기준 외곽선이었던 경우에만 기준 객체를
        // 교체한다. 사각형 안쪽의 구성원인 경우에는 바깥/안쪽 사각형을
        // 그대로 기준으로 유지하고 구성원만 새 형상으로 교체한다.
        if (ReferenceEquals(panel.BasePolyline, oldPanelData) ||
            ReferenceEquals(panel.BasePolyline.Entity, oldPolyline))
        {
            panel.BasePolyline = replacementData;
        }
    }

    /// <summary>
    /// 일반 패널 내부의 치구 레이어 원 중 패널 중심에서 가장 먼 원 최대 4개를
    /// 크기 변경 대상 모서리 구멍으로 선택한다.
    /// 볼트 구멍 레이어와 두께 패널의 원은 제외한다.
    /// </summary>
    private static HashSet<string> FindResizableCornerHoleHandles(
        PanelGroup panel
    )
    {
        if (panel.IsThicknessPanel)
        {
            return new HashSet<string>();
        }

        List<EntityData> candidates = panel.Entities
            .Where(entity => entity.Entity is Circle)
            .Where(entity =>
                !string.Equals(
                    entity.LayerName,
                    "볼트 구멍",
                    StringComparison.OrdinalIgnoreCase
                )
            )
            .Where(entity =>
                string.Equals(
                    entity.LayerName,
                    "치구",
                    StringComparison.OrdinalIgnoreCase
                )
            )
            .Where(entity =>
                entity.CenterX >= panel.BasePolyline.MinX &&
                entity.CenterX <= panel.BasePolyline.MaxX &&
                entity.CenterY >= panel.BasePolyline.MinY &&
                entity.CenterY <= panel.BasePolyline.MaxY
            )
            .OrderByDescending(entity =>
            {
                double dx =
                    entity.CenterX - panel.BasePolyline.CenterBoxX;

                double dy =
                    entity.CenterY - panel.BasePolyline.CenterBoxY;

                return dx * dx + dy * dy;
            })
            .Take(4)
            .ToList();

        // 모서리 구멍은 최소 두 개 이상 발견됐을 때만 크기를 변경한다.
        // 중앙에 원 하나만 있는 도면을 잘못 수정하는 것을 방지한다.
        if (candidates.Count < 2)
        {
            return new HashSet<string>();
        }

        return candidates
            .Select(entity => entity.Handle)
            .ToHashSet();
    }

    /// <summary>
    /// 전 버전의 ResizeAndMoveCornerCircles와 같은 방식으로 처리한다.
    /// 패널 크기 변화율의 평균으로 새 반지름을 구한 뒤 5단위로 반올림하고,
    /// 반지름 변화분만큼 중심을 안쪽으로 보정해 외곽 쪽 간격이 유지되게 한다.
    /// </summary>
    private static bool ResizeAndMoveCornerHole(
        EntityData circleData,
        Circle circle,
        EntityData originalPanel,
        double widthDelta,
        double heightDelta
    )
    {
        double originalWidth = originalPanel.Width;
        double originalHeight = originalPanel.Height;

        double targetWidth = originalWidth + widthDelta;
        double targetHeight = originalHeight + heightDelta;

        if (originalWidth <= 0.0 ||
            originalHeight <= 0.0 ||
            targetWidth <= 0.0 ||
            targetHeight <= 0.0)
        {
            throw new Exception(
                $"구멍 크기 계산에 사용할 패널 크기가 잘못되었습니다. " +
                $"Panel={originalPanel.Handle}, " +
                $"Original={originalWidth}x{originalHeight}, " +
                $"Target={targetWidth}x{targetHeight}"
            );
        }

        double widthScale = targetWidth / originalWidth;
        double heightScale = targetHeight / originalHeight;
        double averageScale = (widthScale + heightScale) / 2.0;

        double oldRadius = circle.Radius;
        const double radiusStep = 2.5;

        // 수정된 모서리 구멍 반지름은 2.5 배수로 반올림한다.
        double newRadius = radiusStep * Math.Round(
            oldRadius * averageScale / radiusStep,
            MidpointRounding.AwayFromZero
        );

        // 너무 작아져 0이 되는 경우를 막는다.
        newRadius = Math.Max(5.0, newRadius);

        double newDiameter = newRadius * 2.0;

        // 평균 배율로 계산하고 반올림한 구멍의 지름(2R)보다
        // 목표 가로 또는 세로가 작으면, 더 짧은 목표 변의 배율만 사용해
        // 구멍 반지름을 다시 계산한다.
        if (targetWidth < newDiameter ||
            targetHeight < newDiameter)
        {
            double shorterSideScale =
                targetWidth <= targetHeight
                    ? widthScale
                    : heightScale;

            newRadius = radiusStep * Math.Round(
                oldRadius * shorterSideScale / radiusStep,
                MidpointRounding.AwayFromZero
            );

            newRadius = Math.Max(5.0, newRadius);
        }

        double radiusDifference = newRadius - oldRadius;
        double moveX = 0.0;
        double moveY = 0.0;

        bool isLeft =
            circleData.CenterX < originalPanel.CenterBoxX;

        bool isRight =
            circleData.CenterX > originalPanel.CenterBoxX;

        bool isTop =
            circleData.CenterY > originalPanel.CenterBoxY;

        bool isBottom =
            circleData.CenterY < originalPanel.CenterBoxY;

        string horizontalSide = isLeft ? "왼쪽" : isRight ? "오른쪽" : "중앙X";
        string verticalSide = isTop ? "위쪽" : isBottom ? "아래쪽" : "중앙Y";

        // 패널 자체의 크기 변화에 따른 이동.
        if (isLeft)
        {
            moveX -= widthDelta / 2.0;
        }
        else if (isRight)
        {
            moveX += widthDelta / 2.0;
        }

        if (isTop)
        {
            moveY += heightDelta / 2.0;
        }
        else if (isBottom)
        {
            moveY -= heightDelta / 2.0;
        }

        // 반지름이 커지면 중심을 패널 안쪽으로 이동시켜
        // 구멍 외곽과 패널 벽 사이의 관계를 유지한다.
        if (isLeft)
        {
            moveX += radiusDifference;
        }
        else if (isRight)
        {
            moveX -= radiusDifference;
        }

        if (isTop)
        {
            moveY -= radiusDifference;
        }
        else if (isBottom)
        {
            moveY += radiusDifference;
        }

        circle.Radius = newRadius;
        circle.Center = new XYZ(
            circle.Center.X + moveX,
            circle.Center.Y + moveY,
            circle.Center.Z
        );


        return Math.Abs(newRadius - oldRadius) > 0.000001;
    }

    /// <summary>
    /// 꼭짓점이 16개인 특수 패널을 변경된 모서리 구멍 반지름에 맞춰 다시 만든다.
    /// 현재 수정된 패널 외곽 크기와 중심은 유지하고, 각 모서리를
    /// (R-4), R, (R-4) 반지름의 90도 호 3개로 구성한다.
    /// </summary>
    private static void AddVertex16PanelPoint(
        LwPolyline polyline,
        double x,
        double y,
        double bulge
    )
    {
        LwPolyline.Vertex vertex = new(
            new XY(x, y)
        )
        {
            Bulge = bulge
        };

        polyline.Vertices.Add(vertex);
    }

    /// <summary>
    /// 가로형 또는 세로형 두께 패널 내부의 빨간 닫힌 사각형인지 확인한다.
    /// 빨간색은 ACI 1 기준이며, 기준 두께 패널 자신과 볼트 구멍은 제외한다.
    /// </summary>
    private static bool IsThicknessPanelRedBlock(
        PanelGroup panel,
        EntityData entity
    )
    {
        if (!panel.IsThicknessPanel ||
            panel.ThicknessDirection == ThicknessPanelDirection.None)
        {
            return false;
        }

        if (ReferenceEquals(entity, panel.BasePolyline))
        {
            return false;
        }

        if (string.Equals(
                entity.LayerName,
                "볼트 구멍",
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (entity.Entity is not LwPolyline polyline)
        {
            return false;
        }

        if (!polyline.IsClosed || polyline.Vertices.Count != 4)
        {
            return false;
        }

        // AutoCAD 기본 빨간색 ACI 번호.
        if (entity.ColorIndex != 1)
        {
            return false;
        }

        const double tolerance = 0.001;

        // 가로형은 좌우 끝 박스, 세로형은 상하 끝 박스를 대상으로 한다.
        if (panel.ThicknessDirection == ThicknessPanelDirection.Horizontal)
        {
            return
                entity.CenterBoxX >= panel.BasePolyline.MinX - tolerance &&
                entity.CenterBoxX <= panel.BasePolyline.MaxX + tolerance &&
                entity.CenterBoxY >= panel.BasePolyline.MinY - panel.SearchMargin - tolerance &&
                entity.CenterBoxY <= panel.BasePolyline.MaxY + panel.SearchMargin + tolerance;
        }

        return
            entity.CenterBoxX >= panel.BasePolyline.MinX - panel.SearchMargin - tolerance &&
            entity.CenterBoxX <= panel.BasePolyline.MaxX + panel.SearchMargin + tolerance &&
            entity.CenterBoxY >= panel.BasePolyline.MinY - tolerance &&
            entity.CenterBoxY <= panel.BasePolyline.MaxY + tolerance;
    }

    private static bool IsInnerWhitePolylineUpTo8Vertices(
        PanelGroup panel,
        EntityData entity
    )
    {
        if (ReferenceEquals(entity, panel.BasePolyline))
        {
            return false;
        }

        if (string.Equals(
                entity.LayerName,
                "볼트 구멍",
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!IsClosedInnerPanelShape(entity))
        {
            return false;
        }

        if (entity.ColorIndex != 0 &&
            entity.ColorIndex != 7)
        {
            return false;
        }

        // 닫힌 4·8꼭짓점 폴리선의 실제 외곽이
        // 바깥 기준 사각형 안에 완전히 들어간 경우만 내부 도형으로 본다.
        return IsCompletelyInside(
            entity,
            panel.BasePolyline,
            0.001
        );
    }

    private static void ResizePolylineFromCenter(
        EntityData data,
        double widthDelta,
        double heightDelta
    )
    {
        double halfWidthDelta = widthDelta / 2.0;
        double halfHeightDelta = heightDelta / 2.0;
        const double tolerance = 0.000001;

        switch (data.Entity)
        {
            case LwPolyline polyline:
                if (polyline.Vertices.Count == 8 &&
                    polyline.Vertices.Any(vertex =>
                        Math.Abs(vertex.Bulge) > tolerance))
                {
                    ResizeEightVertexPolylineKeepingArcSizes(
                        polyline,
                        widthDelta,
                        heightDelta
                    );
                    break;
                }

                foreach (LwPolyline.Vertex vertex in polyline.Vertices)
                {
                    double x = vertex.Location.X;
                    double y = vertex.Location.Y;

                    if (x < data.CenterBoxX - tolerance)
                    {
                        x -= halfWidthDelta;
                    }
                    else if (x > data.CenterBoxX + tolerance)
                    {
                        x += halfWidthDelta;
                    }

                    if (y < data.CenterBoxY - tolerance)
                    {
                        y -= halfHeightDelta;
                    }
                    else if (y > data.CenterBoxY + tolerance)
                    {
                        y += halfHeightDelta;
                    }

                    vertex.Location = new XY(x, y);
                }
                break;

            case Polyline2D polyline:
                foreach (var vertex in polyline.Vertices)
                {
                    double x = vertex.Location.X;
                    double y = vertex.Location.Y;

                    if (x < data.CenterBoxX - tolerance)
                    {
                        x -= halfWidthDelta;
                    }
                    else if (x > data.CenterBoxX + tolerance)
                    {
                        x += halfWidthDelta;
                    }

                    if (y < data.CenterBoxY - tolerance)
                    {
                        y -= halfHeightDelta;
                    }
                    else if (y > data.CenterBoxY + tolerance)
                    {
                        y += halfHeightDelta;
                    }

                    vertex.Location = new XYZ(x, y, vertex.Location.Z);
                }
                break;

            default:
                throw new Exception(
                    $"패널 기준 객체가 폴리선이 아닙니다. Handle={data.Handle}"
                );
        }
    }

    /// <summary>
    /// 호가 포함된 8꼭짓점 폴리선은 호 구간의 두 끝점을 한 쌍으로
    /// 같은 거리만큼 이동한다. 따라서 Bulge, 현 길이 및 호 반지름은
    /// 변하지 않고 호 전체가 이동하며, 사이의 직선 구간만 늘어나거나 줄어든다.
    /// </summary>
    private static void ResizeEightVertexPolylineKeepingArcSizes(
        LwPolyline polyline,
        double widthDelta,
        double heightDelta
    )
    {
        const double tolerance = 0.000001;

        double centerX = (
            polyline.Vertices.Min(vertex => vertex.Location.X) +
            polyline.Vertices.Max(vertex => vertex.Location.X)
        ) / 2.0;

        double centerY = (
            polyline.Vertices.Min(vertex => vertex.Location.Y) +
            polyline.Vertices.Max(vertex => vertex.Location.Y)
        ) / 2.0;

        Dictionary<int, (double MoveX, double MoveY)> arcMoves = new();

        for (int index = 0; index < polyline.Vertices.Count; index++)
        {
            LwPolyline.Vertex start = polyline.Vertices[index];

            if (Math.Abs(start.Bulge) <= tolerance)
            {
                continue;
            }

            int endIndex = (index + 1) % polyline.Vertices.Count;
            LwPolyline.Vertex end = polyline.Vertices[endIndex];

            double arcCenterX =
                (start.Location.X + end.Location.X) / 2.0;

            double arcCenterY =
                (start.Location.Y + end.Location.Y) / 2.0;

            var move = (
                MoveX: GetDirectionalMove(
                    arcCenterX,
                    centerX,
                    widthDelta
                ),
                MoveY: GetDirectionalMove(
                    arcCenterY,
                    centerY,
                    heightDelta
                )
            );

            arcMoves[index] = move;
            arcMoves[endIndex] = move;
        }

        for (int index = 0; index < polyline.Vertices.Count; index++)
        {
            LwPolyline.Vertex vertex = polyline.Vertices[index];

            double moveX;
            double moveY;

            if (arcMoves.TryGetValue(index, out var arcMove))
            {
                moveX = arcMove.MoveX;
                moveY = arcMove.MoveY;
            }
            else
            {
                moveX = GetDirectionalMove(
                    vertex.Location.X,
                    centerX,
                    widthDelta
                );

                moveY = GetDirectionalMove(
                    vertex.Location.Y,
                    centerY,
                    heightDelta
                );
            }

            vertex.Location = new XY(
                vertex.Location.X + moveX,
                vertex.Location.Y + moveY
            );
        }
    }

    private static double GetDirectionalMove(
        double value,
        double center,
        double delta
    )
    {
        const double tolerance = 0.000001;

        if (value < center - tolerance)
        {
            return -delta / 2.0;
        }

        if (value > center + tolerance)
        {
            return delta / 2.0;
        }

        return 0.0;
    }

    private static double GetEntityCenterX(EntityData entity)
    {
        if (entity.Entity is Circle or Arc)
        {
            return entity.CenterX;
        }

        if (entity.Entity is TextEntity or MText or Insert)
        {
            return entity.InsertX;
        }

        return entity.CenterBoxX;
    }

    private static double GetEntityCenterY(EntityData entity)
    {
        if (entity.Entity is Circle or Arc)
        {
            return entity.CenterY;
        }

        if (entity.Entity is TextEntity or MText or Insert)
        {
            return entity.InsertY;
        }

        return entity.CenterBoxY;
    }

    private static void ResizeDimensionByBounds(
        DimensionAligned dimension,
        DimensionBounds oldBounds,
        DimensionBounds newBounds
    )
    {
        dimension.FirstPoint = MapPointByBounds(
            dimension.FirstPoint,
            oldBounds,
            newBounds
        );

        dimension.SecondPoint = MapPointByBounds(
            dimension.SecondPoint,
            oldBounds,
            newBounds
        );

        dimension.DefinitionPoint = MapPointByBounds(
            dimension.DefinitionPoint,
            oldBounds,
            newBounds
        );

        dimension.TextMiddlePoint = MapPointByBounds(
            dimension.TextMiddlePoint,
            oldBounds,
            newBounds
        );

        // 숫자가 직접 입력된 치수 문자는 기존 숫자가 남으므로 자동 측정값으로 되돌린다.
        dimension.Text = string.Empty;
        dimension.UpdateBlock();
    }

    private static XYZ MapPointByBounds(
        XYZ point,
        DimensionBounds oldBounds,
        DimensionBounds newBounds
    )
    {
        return new XYZ(
            MapCoordinateByBounds(
                point.X,
                oldBounds.MinX,
                oldBounds.MaxX,
                newBounds.MinX,
                newBounds.MaxX
            ),
            MapCoordinateByBounds(
                point.Y,
                oldBounds.MinY,
                oldBounds.MaxY,
                newBounds.MinY,
                newBounds.MaxY
            ),
            point.Z
        );
    }

    private static double MapCoordinateByBounds(
        double value,
        double oldMin,
        double oldMax,
        double newMin,
        double newMax
    )
    {
        const double tolerance = 0.000001;

        if (Math.Abs(value - oldMin) <= tolerance)
        {
            return newMin;
        }

        if (Math.Abs(value - oldMax) <= tolerance)
        {
            return newMax;
        }

        if (value < oldMin)
        {
            return newMin - (oldMin - value);
        }

        if (value > oldMax)
        {
            return newMax + (value - oldMax);
        }

        double oldLength = oldMax - oldMin;

        if (Math.Abs(oldLength) <= tolerance)
        {
            return (newMin + newMax) / 2.0;
        }

        double ratio = (value - oldMin) / oldLength;
        return newMin + ratio * (newMax - newMin);
    }

    /// <summary>
    /// 일반 패널과 그 패널에 연결된 두께 패널을 하나의 조립 묶음으로 배치한다.
    /// 먼저 두께 패널을 일반 패널의 위/아래/좌/우에 배치한 뒤,
    /// 조립 묶음 전체 외곽의 오른쪽 끝과 다음 조립 묶음 전체 외곽의 왼쪽 끝 사이가
    /// 정확히 gap이 되도록 X축 방향으로 정렬한다.
    /// </summary>
    private sealed class HoleCircleGroup
    {
        public required string RepresentativeHandle { get; init; }
        public required double CenterX { get; init; }
        public required double CenterY { get; init; }
        public required double Radius { get; init; }
    }

    private sealed class HoleClearanceWarning
    {
        public required int PanelNumber { get; init; }
        public required string BoltHandle { get; init; }
        public required string HoleHandle { get; init; }
        public required double Clearance { get; init; }
        public required double CenterDistance { get; init; }
        public required double BoltRadius { get; init; }
        public required double HoleRadius { get; init; }
    }

    private static void ShowBoltHoleClearanceWarnings(
        IReadOnlyList<PanelGroup> panelGroups,
        double maximumClearance,
        double centerTolerance = 0.001
    )
    {
        List<HoleClearanceWarning> warnings = new();

        foreach (PanelGroup panel in panelGroups)
        {
            List<EntityData> circles = panel.Entities
                .Where(entity => entity.Entity is Circle)
                .GroupBy(entity => entity.Handle)
                .Select(group => group.First())
                .ToList();

            List<HoleCircleGroup> boltHoles = BuildHoleCircleGroups(
                circles.Where(entity =>
                    string.Equals(
                        entity.LayerName,
                        "볼트 구멍",
                        StringComparison.OrdinalIgnoreCase
                    )),
                centerTolerance
            );

            List<HoleCircleGroup> normalHoles = BuildHoleCircleGroups(
                circles.Where(entity =>
                    !ReferenceEquals(entity, panel.BasePolyline) &&
                    !string.Equals(
                        entity.LayerName,
                        "볼트 구멍",
                        StringComparison.OrdinalIgnoreCase
                    )),
                centerTolerance
            );

            foreach (HoleCircleGroup boltHole in boltHoles)
            {
                foreach (HoleCircleGroup normalHole in normalHoles)
                {
                    double dx = boltHole.CenterX - normalHole.CenterX;
                    double dy = boltHole.CenterY - normalHole.CenterY;
                    double centerDistance = Math.Sqrt(dx * dx + dy * dy);
                    double clearance =
                        centerDistance - boltHole.Radius - normalHole.Radius;

                    if (clearance > maximumClearance)
                    {
                        continue;
                    }

                    warnings.Add(new HoleClearanceWarning
                    {
                        PanelNumber = panel.Number,
                        BoltHandle = boltHole.RepresentativeHandle,
                        HoleHandle = normalHole.RepresentativeHandle,
                        Clearance = clearance,
                        CenterDistance = centerDistance,
                        BoltRadius = boltHole.Radius,
                        HoleRadius = normalHole.Radius
                    });
                }
            }
        }

        if (warnings.Count == 0)
        {
            return;
        }


        List<HoleClearanceWarning> ordered = warnings
            .OrderBy(item => item.Clearance)
            .ThenBy(item => item.PanelNumber)
            .ToList();

        const int maxDisplay = 30;
        List<string> lines = new()
        {
            $"볼트 구멍과 일반 구멍 사이 간격이 {maximumClearance:0.###} 이하인 위치가 {ordered.Count}개 발견되었습니다.",
            "",
            "간격 = 중심거리 - 볼트 구멍 반지름 - 일반 구멍 반지름",
            ""
        };

        foreach (HoleClearanceWarning warning in ordered.Take(maxDisplay))
        {
            lines.Add(
                $"패널 {warning.PanelNumber} | " +
                $"볼트={warning.BoltHandle} | " +
                $"구멍={warning.HoleHandle} | " +
                $"간격={warning.Clearance:0.###} | " +
                $"중심거리={warning.CenterDistance:0.###} | " +
                $"R={warning.BoltRadius:0.###}+{warning.HoleRadius:0.###}"
            );
        }

        if (ordered.Count > maxDisplay)
        {
            lines.Add("");
            lines.Add($"나머지 {ordered.Count - maxDisplay}개는 생략되었습니다.");
        }

        lines.Add("");
        lines.Add("경고가 있어도 수정된 DWG는 그대로 저장됩니다.");

        MessageBox.Show(
            string.Join(Environment.NewLine, lines),
            "구멍 간격 경고",
            MessageBoxButtons.OK,
            MessageBoxIcon.Warning
        );
    }

    private static List<HoleCircleGroup> BuildHoleCircleGroups(
        IEnumerable<EntityData> circleEntities,
        double centerTolerance
    )
    {
        List<EntityData> circles = circleEntities
            .Where(entity => entity.Entity is Circle)
            .GroupBy(entity => entity.Handle)
            .Select(group => group.First())
            .ToList();

        List<HoleCircleGroup> result = new();
        HashSet<string> used = new(StringComparer.OrdinalIgnoreCase);

        foreach (EntityData seed in circles)
        {
            if (used.Contains(seed.Handle))
            {
                continue;
            }

            Circle seedCircle = (Circle)seed.Entity;

            List<EntityData> sameCenter = circles
                .Where(candidate => !used.Contains(candidate.Handle))
                .Where(candidate =>
                {
                    Circle circle = (Circle)candidate.Entity;
                    return
                        Math.Abs(circle.Center.X - seedCircle.Center.X) <= centerTolerance &&
                        Math.Abs(circle.Center.Y - seedCircle.Center.Y) <= centerTolerance;
                })
                .ToList();

            foreach (EntityData item in sameCenter)
            {
                used.Add(item.Handle);
            }

            EntityData outermost = sameCenter
                .OrderByDescending(item => ((Circle)item.Entity).Radius)
                .First();

            Circle outerCircle = (Circle)outermost.Entity;

            result.Add(new HoleCircleGroup
            {
                RepresentativeHandle = outermost.Handle,
                CenterX = outerCircle.Center.X,
                CenterY = outerCircle.Center.Y,
                Radius = outerCircle.Radius
            });
        }

        return result;
    }

    private static void ArrangePanelGroupsWithGap(
        IReadOnlyList<PanelGroup> panelGroups,
        double normalPanelGap,
        double thicknessPanelGap,
        IReadOnlyDictionary<PanelGroup, List<PanelGroup>>
            originalNestedVertex16Bindings
    )
    {
        if (double.IsNaN(normalPanelGap) ||
            double.IsInfinity(normalPanelGap) ||
            normalPanelGap < 0.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(normalPanelGap)
            );
        }

        if (double.IsNaN(thicknessPanelGap) ||
            double.IsInfinity(thicknessPanelGap) ||
            thicknessPanelGap < 0.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(thicknessPanelGap)
            );
        }

        List<PanelGroup> normalPanels = panelGroups
            .Where(panel => !panel.IsThicknessPanel)
            .ToList();

        // 수정 전 사각형 안에 있던 16꼭짓점 패널을 원래 바깥 패널에 연결한다.
        Dictionary<PanelGroup, List<PanelGroup>> nestedVertex16Bindings =
            normalPanels.ToDictionary(
                panel => panel,
                panel => originalNestedVertex16Bindings.TryGetValue(
                    panel,
                    out List<PanelGroup>? nestedPanels)
                        ? nestedPanels
                            .Where(normalPanels.Contains)
                            .ToList()
                        : new List<PanelGroup>()
            );

        HashSet<PanelGroup> boundNestedVertex16Panels =
            nestedVertex16Bindings
                .SelectMany(binding => binding.Value)
                .ToHashSet();

        // 중첩 16꼭짓점은 독립 재정렬 대상에서 제외한다.
        // 사각형 패널과 같은 이동량만 받아 계속 내부에 남는다.
        List<PanelGroup> mainPanels = normalPanels
            .Where(panel => !boundNestedVertex16Panels.Contains(panel))
            .OrderBy(panel => GetCurrentBounds(panel.BasePolyline.Entity).MinX)
            .ThenBy(panel => GetCurrentBounds(panel.BasePolyline.Entity).MinY)
            .ToList();

        if (mainPanels.Count == 0)
        {
            return;
        }

        List<PanelGroup> thicknessPanels = panelGroups
            .Where(panel => panel.IsThicknessPanel)
            .ToList();

        // 두께 패널이 원래 어느 일반 패널 주변에 있었는지 먼저 연결한다.
        Dictionary<PanelGroup, List<PanelGroup>> thicknessBindings =
            BindThicknessPanelsToMainPanels(
                mainPanels,
                thicknessPanels
            );


        // 빨간 묶음 안의 일반 패널과 연결된 두께 패널은
        // 위/아래/좌/우 30 간격 위치로 확정한다.
        foreach (PanelGroup mainPanel in mainPanels)
        {
            if (!thicknessBindings.TryGetValue(
                    mainPanel,
                    out List<PanelGroup>? attachedPanels) ||
                attachedPanels.Count == 0)
            {
                continue;
            }

            ArrangeAttachedThicknessPanels(
                mainPanel,
                attachedPanels,
                thicknessPanelGap
            );

        }

        // 첫 번째 조립 묶음은 현재 위치에 고정한다.
        DimensionBounds previousAssemblyBounds =
            GetAssemblyBounds(
                mainPanels[0],
                thicknessBindings[mainPanels[0]],
                nestedVertex16Bindings[mainPanels[0]]
            );

        // 두 번째 조립 묶음부터 이전 조립 묶음 전체 오른쪽 끝에서 gap만큼 띄운다.
        for (int index = 1; index < mainPanels.Count; index++)
        {
            PanelGroup mainPanel = mainPanels[index];
            List<PanelGroup> attachedPanels =
                thicknessBindings[mainPanel];

            DimensionBounds currentAssemblyBounds =
                GetAssemblyBounds(
                    mainPanel,
                    attachedPanels,
                    nestedVertex16Bindings[mainPanel]
                );

            double targetMinX =
                previousAssemblyBounds.MaxX + normalPanelGap;

            double moveX =
                targetMinX - currentAssemblyBounds.MinX;


            MovePanelAssembly(
                mainPanel,
                attachedPanels,
                nestedVertex16Bindings[mainPanel],
                moveX,
                0.0
            );

            previousAssemblyBounds =
                GetAssemblyBounds(
                    mainPanel,
                    attachedPanels,
                    nestedVertex16Bindings[mainPanel]
                );
        }
    }

    /// <summary>
    /// 일반 패널과 연결된 모든 두께 패널의 실제 현재 외곽을 합쳐
    /// 하나의 조립 묶음 바운딩박스로 계산한다.
    /// 치수는 패널과 함께 이동하지만 간격 계산 외곽에서는 제외한다.
    /// </summary>
    private static DimensionBounds GetAssemblyBounds(
        PanelGroup mainPanel,
        IReadOnlyList<PanelGroup> attachedPanels,
        IReadOnlyList<PanelGroup> nestedVertex16Panels
    )
    {
        List<PanelGroup> allPanels = new()
        {
            mainPanel
        };

        allPanels.AddRange(attachedPanels);
        allPanels.AddRange(nestedVertex16Panels);

        double minX = double.MaxValue;
        double minY = double.MaxValue;
        double maxX = double.MinValue;
        double maxY = double.MinValue;
        bool found = false;

        foreach (EntityData entity in allPanels
            .SelectMany(panel => panel.Entities)
            .GroupBy(entity => entity.Handle)
            .Select(group => group.First()))
        {
            if (entity.Entity is Dimension)
            {
                continue;
            }

            try
            {
                var box = entity.Entity.GetBoundingBox();

                minX = Math.Min(minX, box.Min.X);
                minY = Math.Min(minY, box.Min.Y);
                maxX = Math.Max(maxX, box.Max.X);
                maxY = Math.Max(maxY, box.Max.Y);
                found = true;
            }
            catch
            {
                // 외곽을 계산할 수 없는 객체는 간격 계산에서 제외한다.
            }
        }

        if (!found)
        {
            throw new Exception(
                $"{mainPanel.Number}번 조립 패널의 현재 외곽을 계산하지 못했습니다."
            );
        }

        return new DimensionBounds(
            minX,
            minY,
            maxX,
            maxY
        );
    }

    /// <summary>
    /// 일반 패널과 그 패널에 연결된 모든 두께 패널을 같은 거리만큼 이동한다.
    /// 같은 Handle이 중복으로 들어 있어도 한 번만 이동한다.
    /// </summary>
    private static void MovePanelAssembly(
        PanelGroup mainPanel,
        IReadOnlyList<PanelGroup> attachedPanels,
        IReadOnlyList<PanelGroup> nestedVertex16Panels,
        double moveX,
        double moveY
    )
    {
        List<PanelGroup> allPanels = new()
        {
            mainPanel
        };

        allPanels.AddRange(attachedPanels);
        allPanels.AddRange(nestedVertex16Panels);

        foreach (EntityData entity in allPanels
            .SelectMany(panel => panel.Entities)
            .GroupBy(entity => entity.Handle)
            .Select(group => group.First()))
        {
            MoveEntity(
                entity.Entity,
                moveX,
                moveY
            );
        }
    }

    /// <summary>
    /// 바깥 사각형과 내부의 닫힌 4·8꼭짓점 폴리선을 함께 가진 패널 안에
    /// 완전히 들어 있는
    /// 독립 16꼭짓점 패널을 찾아 원래 바깥 패널에 연결한다.
    /// 연결된 16꼭짓점 패널은 재정렬 시 독립적으로 밖으로 빠지지 않고
    /// 바깥 패널과 같은 거리만큼 이동한다.
    /// </summary>
    private static Dictionary<PanelGroup, List<PanelGroup>>
        BindNestedVertex16Panels(
            IReadOnlyList<PanelGroup> normalPanels
        )
    {
        Dictionary<PanelGroup, List<PanelGroup>> result =
            normalPanels.ToDictionary(
                panel => panel,
                _ => new List<PanelGroup>()
            );

        List<PanelGroup> hostPanels = normalPanels
            .Where(panel =>
                !IsVertex16PanelBase(panel.BasePolyline) &&
                IsClosedFourVertexRectangle(panel.BasePolyline) &&
                panel.Entities.Any(entity =>
                    !ReferenceEquals(entity, panel.BasePolyline) &&
                    IsClosedInnerPanelShape(entity) &&
                    IsCompletelyInside(
                        entity,
                        panel.BasePolyline,
                        0.001
                    )
                )
            )
            .ToList();

        List<PanelGroup> vertex16Panels = normalPanels
            .Where(panel => IsVertex16PanelBase(panel.BasePolyline))
            .ToList();

        const double tolerance = 0.001;

        foreach (PanelGroup vertex16Panel in vertex16Panels)
        {
            DimensionBounds vertex16Bounds =
                GetCurrentBounds(vertex16Panel.BasePolyline.Entity);

            PanelGroup? containingPanel = hostPanels
                .Where(hostPanel =>
                {
                    DimensionBounds hostBounds =
                        GetCurrentBounds(hostPanel.BasePolyline.Entity);

                    return
                        vertex16Bounds.MinX >= hostBounds.MinX - tolerance &&
                        vertex16Bounds.MaxX <= hostBounds.MaxX + tolerance &&
                        vertex16Bounds.MinY >= hostBounds.MinY - tolerance &&
                        vertex16Bounds.MaxY <= hostBounds.MaxY + tolerance;
                })
                // 여러 사각형 패널에 포함되면 가장 가까운 작은 외곽에 연결한다.
                .OrderBy(hostPanel =>
                {
                    DimensionBounds hostBounds =
                        GetCurrentBounds(hostPanel.BasePolyline.Entity);

                    return
                        (hostBounds.MaxX - hostBounds.MinX) *
                        (hostBounds.MaxY - hostBounds.MinY);
                })
                .FirstOrDefault();

            if (containingPanel != null)
            {
                result[containingPanel].Add(vertex16Panel);
            }
        }

        return result;
    }

    /// <summary>
    /// 각 두께 패널을 수정 전 위치에서 가장 가까운 일반 패널에 연결한다.
    /// 단순 중심 거리 대신 두 외곽 사이의 실제 최소 거리를 사용한다.
    /// </summary>
    private static Dictionary<PanelGroup, List<PanelGroup>>
        BindThicknessPanelsToMainPanels(
            IReadOnlyList<PanelGroup> mainPanels,
            IReadOnlyList<PanelGroup> thicknessPanels
        )
    {
        Dictionary<PanelGroup, List<PanelGroup>> result =
            mainPanels.ToDictionary(
                panel => panel,
                _ => new List<PanelGroup>()
            );

        foreach (PanelGroup thicknessPanel in thicknessPanels)
        {
            DimensionBounds thicknessBounds =
                GetCurrentBounds(thicknessPanel.BasePolyline.Entity);

            PanelGroup nearestMainPanel = mainPanels
                .OrderBy(mainPanel =>
                    GetBoundsDistanceSquared(
                        thicknessBounds,
                        GetCurrentBounds(mainPanel.BasePolyline.Entity)
                    ))
                .ThenBy(mainPanel =>
                {
                    DimensionBounds mainBounds =
                        GetCurrentBounds(mainPanel.BasePolyline.Entity);

                    double thicknessCenterX =
                        (thicknessBounds.MinX + thicknessBounds.MaxX) / 2.0;

                    double thicknessCenterY =
                        (thicknessBounds.MinY + thicknessBounds.MaxY) / 2.0;

                    double mainCenterX =
                        (mainBounds.MinX + mainBounds.MaxX) / 2.0;

                    double mainCenterY =
                        (mainBounds.MinY + mainBounds.MaxY) / 2.0;

                    double dx = thicknessCenterX - mainCenterX;
                    double dy = thicknessCenterY - mainCenterY;

                    return dx * dx + dy * dy;
                })
                .First();

            result[nearestMainPanel].Add(thicknessPanel);
        }

        return result;
    }

    private static double GetBoundsDistanceSquared(
        DimensionBounds first,
        DimensionBounds second
    )
    {
        double dx = 0.0;
        double dy = 0.0;

        if (first.MaxX < second.MinX)
        {
            dx = second.MinX - first.MaxX;
        }
        else if (second.MaxX < first.MinX)
        {
            dx = first.MinX - second.MaxX;
        }

        if (first.MaxY < second.MinY)
        {
            dy = second.MinY - first.MaxY;
        }
        else if (second.MaxY < first.MinY)
        {
            dy = first.MinY - second.MaxY;
        }

        return dx * dx + dy * dy;
    }

    /// <summary>
    /// 가로형 두께 패널은 일반 패널 중심 X에 맞춘 뒤 각각 위/아래로 배치한다.
    /// 세로형 두께 패널은 일반 패널 중심 Y에 맞춘 뒤 각각 왼쪽/오른쪽으로 배치한다.
    /// 같은 방향에 여러 개가 있으면 바깥쪽으로 gap 간격을 두고 연속 배치한다.
    /// </summary>
    private static void ArrangeAttachedThicknessPanels(
        PanelGroup mainPanel,
        IReadOnlyList<PanelGroup> attachedPanels,
        double gap
    )
    {
        DimensionBounds mainBounds =
            GetCurrentBounds(mainPanel.BasePolyline.Entity);

        double mainCenterX =
            (mainBounds.MinX + mainBounds.MaxX) / 2.0;

        double mainCenterY =
            (mainBounds.MinY + mainBounds.MaxY) / 2.0;

        List<PanelGroup> horizontalPanels = attachedPanels
            .Where(panel =>
                panel.ThicknessDirection == ThicknessPanelDirection.Horizontal)
            .OrderBy(panel =>
            {
                DimensionBounds bounds =
                    GetCurrentBounds(panel.BasePolyline.Entity);

                return (bounds.MinY + bounds.MaxY) / 2.0;
            })
            .ToList();

        List<PanelGroup> verticalPanels = attachedPanels
            .Where(panel =>
                panel.ThicknessDirection == ThicknessPanelDirection.Vertical)
            .OrderBy(panel =>
            {
                DimensionBounds bounds =
                    GetCurrentBounds(panel.BasePolyline.Entity);

                return (bounds.MinX + bounds.MaxX) / 2.0;
            })
            .ToList();

        // 가로형 두께 패널은 원래 일반 패널보다 아래에 있던 것은 아래,
        // 위에 있던 것은 위에 둔다. 둘이 있으면 자연스럽게 하나씩 위/아래로 간다.
        List<PanelGroup> bottomPanels = horizontalPanels
            .Where(panel =>
            {
                DimensionBounds bounds =
                    GetCurrentBounds(panel.BasePolyline.Entity);

                double centerY =
                    (bounds.MinY + bounds.MaxY) / 2.0;

                return centerY < mainCenterY;
            })
            .OrderByDescending(panel =>
                GetCurrentBounds(panel.BasePolyline.Entity).MaxY)
            .ToList();

        List<PanelGroup> topPanels = horizontalPanels
            .Where(panel => !bottomPanels.Contains(panel))
            .OrderBy(panel =>
                GetCurrentBounds(panel.BasePolyline.Entity).MinY)
            .ToList();


        double nextTopMinY = mainBounds.MaxY + gap;

        foreach (PanelGroup panel in topPanels)
        {
            DimensionBounds bounds =
                GetCurrentBounds(panel.BasePolyline.Entity);

            double panelCenterX =
                (bounds.MinX + bounds.MaxX) / 2.0;

            double moveX = mainCenterX - panelCenterX;
            double moveY = nextTopMinY - bounds.MinY;


            MovePanelGroup(panel, moveX, moveY);

            DimensionBounds movedBounds =
                GetCurrentBounds(panel.BasePolyline.Entity);

            nextTopMinY = movedBounds.MaxY + gap;
        }

        double nextBottomMaxY = mainBounds.MinY - gap;

        foreach (PanelGroup panel in bottomPanels)
        {
            DimensionBounds bounds =
                GetCurrentBounds(panel.BasePolyline.Entity);

            double panelCenterX =
                (bounds.MinX + bounds.MaxX) / 2.0;

            double moveX = mainCenterX - panelCenterX;
            double moveY = nextBottomMaxY - bounds.MaxY;


            MovePanelGroup(panel, moveX, moveY);

            DimensionBounds movedBounds =
                GetCurrentBounds(panel.BasePolyline.Entity);

            nextBottomMaxY = movedBounds.MinY - gap;
        }

        // 세로형 두께 패널도 원래 좌우 방향을 유지한다.
        List<PanelGroup> leftPanels = verticalPanels
            .Where(panel =>
            {
                DimensionBounds bounds =
                    GetCurrentBounds(panel.BasePolyline.Entity);

                double centerX =
                    (bounds.MinX + bounds.MaxX) / 2.0;

                return centerX < mainCenterX;
            })
            .OrderByDescending(panel =>
                GetCurrentBounds(panel.BasePolyline.Entity).MaxX)
            .ToList();

        List<PanelGroup> rightPanels = verticalPanels
            .Where(panel => !leftPanels.Contains(panel))
            .OrderBy(panel =>
                GetCurrentBounds(panel.BasePolyline.Entity).MinX)
            .ToList();


        double nextLeftMaxX = mainBounds.MinX - gap;

        foreach (PanelGroup panel in leftPanels)
        {
            DimensionBounds bounds =
                GetCurrentBounds(panel.BasePolyline.Entity);

            double panelCenterY =
                (bounds.MinY + bounds.MaxY) / 2.0;

            double moveX = nextLeftMaxX - bounds.MaxX;
            double moveY = mainCenterY - panelCenterY;


            MovePanelGroup(panel, moveX, moveY);

            DimensionBounds movedBounds =
                GetCurrentBounds(panel.BasePolyline.Entity);

            nextLeftMaxX = movedBounds.MinX - gap;
        }

        double nextRightMinX = mainBounds.MaxX + gap;

        foreach (PanelGroup panel in rightPanels)
        {
            DimensionBounds bounds =
                GetCurrentBounds(panel.BasePolyline.Entity);

            double panelCenterY =
                (bounds.MinY + bounds.MaxY) / 2.0;

            double moveX = nextRightMinX - bounds.MinX;
            double moveY = mainCenterY - panelCenterY;


            MovePanelGroup(panel, moveX, moveY);

            DimensionBounds movedBounds =
                GetCurrentBounds(panel.BasePolyline.Entity);

            nextRightMinX = movedBounds.MaxX + gap;
        }
    }

    private static void MovePanelGroup(
        PanelGroup panel,
        double moveX,
        double moveY
    )
    {
        foreach (EntityData entity in panel.Entities
            .GroupBy(x => x.Handle)
            .Select(group => group.First()))
        {
            MoveEntity(entity.Entity, moveX, moveY);
        }

        if (!panel.Entities.Any(x => x.Handle == panel.BasePolyline.Handle))
        {
            MoveEntity(panel.BasePolyline.Entity, moveX, moveY);
        }
    }

    private static DimensionBounds GetCurrentBounds(Entity entity)
    {
        var box = entity.GetBoundingBox();

        return new DimensionBounds(
            box.Min.X,
            box.Min.Y,
            box.Max.X,
            box.Max.Y
        );
    }

    /// <summary>
    /// 폴리선의 벌지 호 외곽을 제외하고 꼭짓점 좌표만으로 범위를 계산한다.
    /// 16꼭짓점 패널에서 호의 돌출 끝이 아니라 직선 끝을 크기 기준으로
    /// 사용할 때 호출한다. 폴리선이 아니거나 꼭짓점이 없으면 일반 외곽을 쓴다.
    /// </summary>
    private static DimensionBounds GetPolylineVertexBounds(Entity entity)
    {
        switch (entity)
        {
            case LwPolyline polyline when polyline.Vertices.Count > 0:
                return new DimensionBounds(
                    polyline.Vertices.Min(vertex => vertex.Location.X),
                    polyline.Vertices.Min(vertex => vertex.Location.Y),
                    polyline.Vertices.Max(vertex => vertex.Location.X),
                    polyline.Vertices.Max(vertex => vertex.Location.Y)
                );

            case Polyline2D polyline when polyline.Vertices.Count > 0:
                return new DimensionBounds(
                    polyline.Vertices.Min(vertex => vertex.Location.X),
                    polyline.Vertices.Min(vertex => vertex.Location.Y),
                    polyline.Vertices.Max(vertex => vertex.Location.X),
                    polyline.Vertices.Max(vertex => vertex.Location.Y)
                );

            default:
                return GetCurrentBounds(entity);
        }
    }

    private static void MoveEntity(
        Entity entity,
        double moveX,
        double moveY
    )
    {
        switch (entity)
        {
            case DimensionAligned dimension:
                dimension.FirstPoint = new XYZ(
                    dimension.FirstPoint.X + moveX,
                    dimension.FirstPoint.Y + moveY,
                    dimension.FirstPoint.Z
                );

                dimension.SecondPoint = new XYZ(
                    dimension.SecondPoint.X + moveX,
                    dimension.SecondPoint.Y + moveY,
                    dimension.SecondPoint.Z
                );

                dimension.DefinitionPoint = new XYZ(
                    dimension.DefinitionPoint.X + moveX,
                    dimension.DefinitionPoint.Y + moveY,
                    dimension.DefinitionPoint.Z
                );

                dimension.TextMiddlePoint = new XYZ(
                    dimension.TextMiddlePoint.X + moveX,
                    dimension.TextMiddlePoint.Y + moveY,
                    dimension.TextMiddlePoint.Z
                );

                dimension.UpdateBlock();
                break;

            case LwPolyline polyline:
                foreach (LwPolyline.Vertex vertex in polyline.Vertices)
                {
                    vertex.Location = new XY(
                        vertex.Location.X + moveX,
                        vertex.Location.Y + moveY
                    );
                }
                break;

            case Polyline2D polyline:
                foreach (var vertex in polyline.Vertices)
                {
                    vertex.Location = new XYZ(
                        vertex.Location.X + moveX,
                        vertex.Location.Y + moveY,
                        vertex.Location.Z
                    );
                }
                break;

            case Line line:
                line.StartPoint = new XYZ(
                    line.StartPoint.X + moveX,
                    line.StartPoint.Y + moveY,
                    line.StartPoint.Z
                );
                line.EndPoint = new XYZ(
                    line.EndPoint.X + moveX,
                    line.EndPoint.Y + moveY,
                    line.EndPoint.Z
                );
                break;

            // ACadSharp에서 Arc는 Circle 계열이므로
            // 반드시 Arc를 Circle보다 먼저 검사해야 한다.
            case Arc arc:
                arc.Center = new XYZ(
                    arc.Center.X + moveX,
                    arc.Center.Y + moveY,
                    arc.Center.Z
                );
                break;

            case Circle circle:
                circle.Center = new XYZ(
                    circle.Center.X + moveX,
                    circle.Center.Y + moveY,
                    circle.Center.Z
                );
                break;

            case TextEntity text:
                text.InsertPoint = new XYZ(
                    text.InsertPoint.X + moveX,
                    text.InsertPoint.Y + moveY,
                    text.InsertPoint.Z
                );
                break;

            case MText mtext:
                mtext.InsertPoint = new XYZ(
                    mtext.InsertPoint.X + moveX,
                    mtext.InsertPoint.Y + moveY,
                    mtext.InsertPoint.Z
                );
                break;

            case Insert insert:
                insert.InsertPoint = new XYZ(
                    insert.InsertPoint.X + moveX,
                    insert.InsertPoint.Y + moveY,
                    insert.InsertPoint.Z
                );
                break;
        }
    }

    internal readonly record struct DimensionBounds(
        double MinX,
        double MinY,
        double MaxX,
        double MaxY
    );

    /// <summary>
    /// 수정된 DWG를 원본과 다른 경로에 저장한다.
    /// 이후 버전 2 수정 작업이 추가되면 마지막 단계에서 호출한다.
    /// </summary>
    private static void SaveAsNewDwg(
        CadDocument document,
        string outputPath
    )
    {
        // 인식·크기 계산이 끝난 작업 문서의 최종 상태만 Snapshot/Plan으로
        // 넘긴다. Builder는 Model Space 엔티티를 Clone하지 않고 새 객체로
        // 재작성하므로 원본 Handle/Owner/치수 익명 블록이 따라오지 않는다.
        DrawingSnapshot snapshot = DrawingSnapshot.Capture(document);
        DrawingPlan plan = DrawingPlan.Create(snapshot);

        DwgDocumentBuilder builder = new();
        builder.Save(plan, outputPath);
    }

    /// <summary>
    /// ACadSharp가 생성한 치수 그래픽 블록을 AutoCAD가 저장하는 형식과
    /// 동일하게 정리한다. 치수 본체와 화면에 보이는 문자/선은 유지한다.
    /// </summary>
    private static void NormalizeGeneratedDimensions(
        CadDocument document
    )
    {
        List<Dimension> dimensions = document.Entities
            .OfType<Dimension>()
            .ToList();

        // 이름 충돌 없이 *D0, *D1 ... 순서로 바꾸기 위해 먼저 임시
        // 이름을 부여한다. ACadSharp 기본 이름 *D{Handle}은 AutoCAD가
        // 파일을 열 때 다시 고치는 비표준 이름이다.
        for (int index = 0; index < dimensions.Count; index++)
        {
            BlockRecord? block = dimensions[index].Block;
            if (block != null)
            {
                block.Name = $"*D_TMP_{block.Handle:X}_{index}";
            }
        }

        for (int index = 0; index < dimensions.Count; index++)
        {
            Dimension dimension = dimensions[index];
            BlockRecord? block = dimension.Block;

            if (block == null)
            {
                throw new InvalidDataException(
                    $"치수 그래픽 블록이 없습니다. Handle={dimension.Handle:X}"
                );
            }

            block.Name = $"*D{index}";
            block.IsAnonymous = true;
            block.BlockEntity.IsInvisible = false;
            block.BlockEnd.IsInvisible = false;

            foreach (Entity entity in block.Entities)
            {
                entity.IsInvisible = false;

                // ACadSharp가 치수 문자에 기본값 None(0)을 기록하지만,
                // AutoCAD의 유효한 기본값은 AtLeast(1)이다.
                if (entity is MText dimensionText)
                {
                    dimensionText.LineSpacingStyle =
                        LineSpacingStyleType.AtLeast;
                }
            }

            // AutoCAD가 AUDIT/저장 시 복구하던 DIMSTYLE → DIMENSION
            // 영구 참조를 미리 등록한다.
            if (dimension.Style != null &&
                !dimension.Style.Reactors.Any(item =>
                    ReferenceEquals(item, dimension)
                ))
            {
                dimension.Style.AddReactor(dimension);
            }
        }

        // AutoCAD가 첫 저장 때 자동으로 추가하던 표준 변수다.
        document.DictionaryVariables?.AddOrUpdateVariable(
            "DIMASSOC",
            "1"
        );
    }

    private static void NormalizeEntityVisibility(
        CadDocument document
    )
    {
        HashSet<Entity> normalizedEntities = new();

        foreach (BlockRecord block in document.BlockRecords)
        {
            foreach (Entity entity in block.Entities)
            {
                if (normalizedEntities.Add(entity))
                {
                    entity.IsInvisible = false;
                }
            }
        }

        // 라이브러리 버전에 따라 Model Space 열거가 BlockRecords와
        // 완전히 같지 않을 수 있으므로 문서 엔티티도 한 번 더 확인한다.
        foreach (Entity entity in document.Entities)
        {
            if (normalizedEntities.Add(entity))
            {
                entity.IsInvisible = false;
            }
        }
    }

    /// <summary>
    /// 생성된 DWG와 같은 폴더에 원본/수정 후 구성요소 보고서를 저장한다.
    /// 원본 보고서는 도면 수정 전에 만든 문자열을 사용하므로 실제 입력
    /// 파일 상태와 새 CadDocument 상태를 서로 비교할 수 있다.
    /// </summary>
    private static void SaveDocumentComponentReports(
        string outputDwgPath,
        string originalDocumentComponentReport,
        CadDocument cleanDocument
    )
    {
        string outputDirectory =
            Path.GetDirectoryName(outputDwgPath)
            ?? throw new Exception(
                "출력 DWG 파일의 폴더를 찾지 못했습니다."
            );

        string outputFileName =
            Path.GetFileNameWithoutExtension(outputDwgPath);

        string originalReportPath = Path.Combine(
            outputDirectory,
            $"{outputFileName}_원본_구성요소.txt"
        );

        string modifiedReportPath = Path.Combine(
            outputDirectory,
            $"{outputFileName}_수정후_구성요소.txt"
        );

        File.WriteAllText(
            originalReportPath,
            originalDocumentComponentReport,
            new UTF8Encoding(true)
        );

        File.WriteAllText(
            modifiedReportPath,
            BuildDocumentComponentReport(
                cleanDocument,
                "수정 후 새 도면"
            ),
            new UTF8Encoding(true)
        );
    }

    /// <summary>
    /// 프록시 경고 원인을 비교할 수 있도록 문서의 DXF 클래스, 테이블,
    /// Layout, BlockRecord 및 각 공간의 엔티티를 한 보고서로 만든다.
    /// </summary>
    private static string BuildDocumentComponentReport(
        CadDocument document,
        string reportTitle
    )
    {
        StringBuilder builder = new();

        builder.AppendLine($"===== {reportTitle} 구성요소 =====");
        builder.AppendLine($"작성 시각: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        builder.AppendLine($"DWG 버전: {document.Header.Version}");
        builder.AppendLine($"코드 페이지: {document.Header.CodePage}");
        builder.AppendLine($"Handle Seed: {document.Header.HandleSeed:X}");
        builder.AppendLine();

        WriteDxfClassReport(builder, document);
        WriteTableReport(builder, document);
        WriteLayoutReport(builder, document);
        WriteBlockAndEntityReport(builder, document);

        return builder.ToString();
    }

    private static void WriteDxfClassReport(
        StringBuilder builder,
        CadDocument document
    )
    {
        builder.AppendLine("[DXF CLASS / 프록시 확인]");
        builder.AppendLine($"CLASS 수: {document.Classes.Count}");

        int index = 0;
        foreach (ACadSharp.Classes.DxfClass dxfClass in
            document.Classes.OrderBy(item => item.ClassNumber))
        {
            builder.AppendLine(
                $"  [{index++}] Number={dxfClass.ClassNumber}, " +
                $"DXF={dxfClass.DxfName}, " +
                $"C++={dxfClass.CppClassName}, " +
                $"Application={dxfClass.ApplicationName}, " +
                $"Instances={dxfClass.InstanceCount}, " +
                $"Entity={dxfClass.IsAnEntity}, " +
                $"WasProxy={dxfClass.WasZombie}, " +
                $"ProxyFlags={dxfClass.ProxyFlags}, " +
                $"Version={dxfClass.DwgVersion}"
            );
        }

        builder.AppendLine();
    }

    private static void WriteTableReport(
        StringBuilder builder,
        CadDocument document
    )
    {
        builder.AppendLine("[TABLE 요약]");
        builder.AppendLine($"레이어: {document.Layers.Count}");
        foreach (Layer layer in document.Layers.OrderBy(item => item.Name))
        {
            builder.AppendLine(
                $"  Layer: Name={layer.Name}, " +
                $"Handle={layer.Handle:X}, " +
                $"Color={layer.Color.Index}, " +
                $"LineType={layer.LineType?.Name ?? "(없음)"}"
            );
        }

        builder.AppendLine($"선종류: {document.LineTypes.Count}");
        foreach (LineType lineType in
            document.LineTypes.OrderBy(item => item.Name))
        {
            builder.AppendLine(
                $"  LineType: Name={lineType.Name}, " +
                $"Handle={lineType.Handle:X}"
            );
        }

        builder.AppendLine($"문자 스타일: {document.TextStyles.Count}");
        foreach (TextStyle textStyle in
            document.TextStyles.OrderBy(item => item.Name))
        {
            builder.AppendLine(
                $"  TextStyle: Name={textStyle.Name}, " +
                $"Handle={textStyle.Handle:X}, " +
                $"Height={textStyle.Height:0.######}, " +
                $"LastHeight={textStyle.LastHeight:0.######}, " +
                $"Width={textStyle.Width:0.######}, " +
                $"Font={textStyle.Filename}, " +
                $"BigFont={textStyle.BigFontFilename}"
            );
        }

        builder.AppendLine($"치수 스타일: {document.DimensionStyles.Count}");
        foreach (DimensionStyle dimensionStyle in
            document.DimensionStyles.OrderBy(item => item.Name))
        {
            builder.AppendLine(
                $"  DimStyle: Name={dimensionStyle.Name}, " +
                $"Handle={dimensionStyle.Handle:X}, " +
                $"TextStyle={dimensionStyle.Style?.Name ?? "(없음)"}, " +
                $"TextHeight={dimensionStyle.TextHeight:0.######}, " +
                $"ArrowSize={dimensionStyle.ArrowSize:0.######}, " +
                $"ScaleFactor={dimensionStyle.ScaleFactor:0.######}, " +
                $"LineType={dimensionStyle.LineType?.Name ?? "(없음)"}, " +
                $"ArrowBlock={dimensionStyle.ArrowBlock?.Name ?? "(없음)"}"
            );
        }

        builder.AppendLine($"블록 레코드: {document.BlockRecords.Count}");
        builder.AppendLine($"등록 앱: {document.AppIds.Count}");
        builder.AppendLine($"UCS: {document.UCSs.Count}");
        builder.AppendLine($"View: {document.Views.Count}");
        builder.AppendLine($"VPort: {document.VPorts.Count}");
        builder.AppendLine();
    }

    private static void WriteLayoutReport(
        StringBuilder builder,
        CadDocument document
    )
    {
        builder.AppendLine("[LAYOUT]");

        List<Layout> layouts = document.Layouts?.ToList()
            ?? new List<Layout>();

        builder.AppendLine($"Layout 수: {layouts.Count}");
        foreach (Layout layout in layouts.OrderBy(item => item.TabOrder))
        {
            builder.AppendLine(
                $"  Name={layout.Name}, " +
                $"Handle={layout.Handle:X}, " +
                $"TabOrder={layout.TabOrder}, " +
                $"PaperSpace={layout.IsPaperSpace}, " +
                $"Block={layout.AssociatedBlock?.Name ?? "(없음)"}, " +
                $"EntityCount={layout.AssociatedBlock?.Entities.Count ?? 0}"
            );
        }

        builder.AppendLine();
    }

    private static void WriteBlockAndEntityReport(
        StringBuilder builder,
        CadDocument document
    )
    {
        builder.AppendLine("[BLOCK / ENTITY]");

        foreach (BlockRecord block in
            document.BlockRecords.OrderBy(item => item.Name))
        {
            builder.AppendLine(
                $"Block: Name={block.Name}, " +
                $"Handle={block.Handle:X}, " +
                $"EntityCount={block.Entities.Count}"
            );

            foreach (IGrouping<string, Entity> group in
                block.Entities
                    .GroupBy(entity => entity.ObjectName)
                    .OrderBy(group => group.Key))
            {
                builder.AppendLine(
                    $"  종류 합계: {group.Key} = {group.Count()}"
                );
            }

            int entityIndex = 0;
            foreach (Entity entity in block.Entities)
            {
                builder.Append(
                    $"  [{entityIndex++}] " +
                    $"DXF={entity.ObjectName}, " +
                    $"CLR={entity.GetType().FullName}, " +
                    $"Handle={entity.Handle:X}, " +
                    $"Layer={entity.Layer?.Name ?? "(없음)"}, " +
                    $"Color={entity.Color.Index}"
                );

                switch (entity)
                {
                    case TextEntity text:
                        builder.Append(
                            $", TextStyle={text.Style?.Name ?? "(없음)"}, " +
                            $"Height={text.Height:0.######}"
                        );
                        break;

                    case MText mText:
                        builder.Append(
                            $", TextStyle={mText.Style?.Name ?? "(없음)"}, " +
                            $"Height={mText.Height:0.######}"
                        );
                        break;

                    case Dimension dimension:
                        builder.Append(
                            $", DimStyle={dimension.Style?.Name ?? "(없음)"}, " +
                            $"Measurement={dimension.Measurement:0.######}, " +
                            $"DimBlock={dimension.Block?.Name ?? "(없음)"}"
                        );
                        break;

                    case Insert insert:
                        builder.Append(
                            $", InsertBlock={insert.Block?.Name ?? "(없음)"}"
                        );
                        break;
                }

                builder.AppendLine();
            }

            builder.AppendLine();
        }
    }

    /// <summary>
    /// 원본과 같은 DWG 버전으로 새 문서를 만들고 수정된 Model Space
    /// 객체를 복제한다. 문자와 치수를 유지하면서 원본의 시스템 사전,
    /// Handle 및 Owner 연결이 새 출력 파일로 따라오지 않게 한다.
    /// </summary>
    private static CadDocument CreateCleanOutputDocument(
        CadDocument sourceDocument
    )
    {
        // 원본 문서 자체를 다시 저장하면 원본의 ACDBPLACEHOLDER와
        // *Active VPort 같은 시스템 객체 및 기존 Handle이 함께 따라온다.
        // 원본과 같은 DWG 버전의 새 문서를 먼저 만들고, 실제 출력에
        // 필요한 스타일과 엔티티만 옮겨 시스템 객체를 정상 상태로 만든다.
        CadDocument cleanDocument = new(
            sourceDocument.Header.Version
        );

        // CNC에서 CTABLESTYLE/프록시 경고를 만드는 최신 기본 사전과
        // 그 시스템 변수 참조를 함께 제거한다.
        RemoveModernDefaultObjects(cleanDocument);

        // 새 문서 생성 시 Paper Space에 자동으로 들어가는 Viewport
        // 엔티티는 CNC 출력에 필요하지 않으므로 제외한다. VPORT 테이블의
        // *Active 레코드는 유지하며 아래에서 도면 범위와 일치시킨다.
        RemoveGeneratedViewports(cleanDocument);

        // AC1015 계열에서 한글 문자와 Layout 이름이 손상되지 않도록
        // 원본 코드 페이지를 그대로 유지한다.
        cleanDocument.Header.CodePage =
            sourceDocument.Header.CodePage;
        cleanDocument.Header.ShowModelSpace = true;

        // TEXT와 DIMENSION을 추가하기 전에 원본 스타일을 새 문서에
        // 구성해야 글꼴, 문자 높이, 화살표 크기 등이 유지된다.
        CopySourceDrawingStyles(
            sourceDocument,
            cleanDocument
        );

        List<string> skippedEntityTypes = new();

        foreach (Entity sourceEntity in sourceDocument.Entities)
        {
            // Paper Space Viewport 엔티티는 새 문서의 Layout 구조와
            // 소유자 참조가 다르므로 원본 객체를 복제하지 않는다.
            if (sourceEntity is Viewport)
            {
                continue;
            }

            if (!IsSupportedCleanOutputEntity(sourceEntity))
            {
                skippedEntityTypes.Add(sourceEntity.ObjectName);
                continue;
            }

            Entity clonedEntity =
                (Entity)sourceEntity.Clone();

            // 원본 문서의 확장 사전 및 Handle/Owner 참조가 새 파일로
            // 따라오지 않게 제거한 뒤 새 문서에 등록한다.
            RemoveExtendedDictionaryFromClone(clonedEntity);
            cleanDocument.Entities.Add(clonedEntity);

            // 치수 본체와 익명 *D 그래픽 블록을 새 문서 안에서 함께
            // 생성한다. 따라서 치수와 텍스트를 삭제하지 않고 유지한다.
            if (clonedEntity is Dimension dimension)
            {
                dimension.UpdateBlock();
            }
        }

        if (skippedEntityTypes.Count > 0)
        {
            string skippedTypes = string.Join(
                ", ",
                skippedEntityTypes
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(name => name)
            );

            throw new NotSupportedException(
                "새 DWG 재구성에서 아직 지원하지 않는 객체가 있습니다: " +
                skippedTypes +
                "\n객체가 누락된 도면을 저장하지 않도록 작업을 중단했습니다."
            );
        }

        if (cleanDocument.Entities.Count == 0 &&
            sourceDocument.Entities.Count > 0)
        {
            throw new Exception(
                "새 DWG로 옮길 수 있는 지원 객체가 없습니다."
            );
        }

        // 새 문서는 기본 화면 중심과 도면 범위가 (0, 0)에 머문다.
        // 실제 출력 객체 범위로 갱신하지 않으면 정상 객체가 저장되어도
        // 파일을 처음 열었을 때 빈 화면처럼 보일 수 있다.
        UpdateCleanDocumentDisplayBounds(cleanDocument);

        // 새 문서에 실제로 들어간 객체를 기준으로 CLASS 테이블을 다시
        // 구성해 원본의 ObjectDBX/Proxy 클래스 정보가 남지 않게 한다.
        cleanDocument.UpdateDxfClasses(true);

        return cleanDocument;
    }

    /// <summary>
    /// 원본 객체의 최종 좌표와 형상값만 사용하여 새 기본 도형을 만든다.
    /// POLYLINE2D는 LWPOLYLINE으로 변환하지 않고 원래 형식을 유지한다.
    /// </summary>
    private static Entity? CreateCleanGeometryEntity(
        Entity sourceEntity,
        CadDocument targetDocument
    )
    {
        Entity? newEntity;

        switch (sourceEntity)
        {
            case Line sourceLine:
                newEntity = new Line(
                    new XYZ(
                        sourceLine.StartPoint.X,
                        sourceLine.StartPoint.Y,
                        sourceLine.StartPoint.Z
                    ),
                    new XYZ(
                        sourceLine.EndPoint.X,
                        sourceLine.EndPoint.Y,
                        sourceLine.EndPoint.Z
                    )
                )
                {
                    Normal = sourceLine.Normal,
                    Thickness = sourceLine.Thickness
                };
                break;

            case Arc sourceArc:
                newEntity = new Arc(
                    new XYZ(
                        sourceArc.Center.X,
                        sourceArc.Center.Y,
                        sourceArc.Center.Z
                    ),
                    sourceArc.Radius,
                    sourceArc.StartAngle,
                    sourceArc.EndAngle
                )
                {
                    Normal = sourceArc.Normal,
                    Thickness = sourceArc.Thickness
                };
                break;

            case Circle sourceCircle:
                newEntity = new Circle(
                    new XYZ(
                        sourceCircle.Center.X,
                        sourceCircle.Center.Y,
                        sourceCircle.Center.Z
                    ),
                    sourceCircle.Radius
                )
                {
                    Normal = sourceCircle.Normal,
                    Thickness = sourceCircle.Thickness
                };
                break;

            case LwPolyline sourcePolyline:
            {
                LwPolyline newPolyline = new()
                {
                    ConstantWidth = sourcePolyline.ConstantWidth,
                    Elevation = sourcePolyline.Elevation,
                    Flags = sourcePolyline.Flags,
                    Normal = sourcePolyline.Normal,
                    Thickness = sourcePolyline.Thickness
                };

                foreach (LwPolyline.Vertex sourceVertex in
                    sourcePolyline.Vertices)
                {
                    newPolyline.Vertices.Add(
                        new LwPolyline.Vertex(
                            new XY(
                                sourceVertex.Location.X,
                                sourceVertex.Location.Y
                            )
                        )
                        {
                            Bulge = sourceVertex.Bulge,
                            CurveTangent = sourceVertex.CurveTangent,
                            EndWidth = sourceVertex.EndWidth,
                            Flags = sourceVertex.Flags,
                            Id = sourceVertex.Id,
                            StartWidth = sourceVertex.StartWidth
                        }
                    );
                }

                newEntity = newPolyline;
                break;
            }

            case Polyline2D sourcePolyline:
            {
                Polyline2D newPolyline = new()
                {
                    Elevation = sourcePolyline.Elevation,
                    EndWidth = sourcePolyline.EndWidth,
                    Flags = sourcePolyline.Flags,
                    MatchVerticesEntityProperties = true,
                    Normal = sourcePolyline.Normal,
                    SmoothSurface = sourcePolyline.SmoothSurface,
                    StartWidth = sourcePolyline.StartWidth,
                    Thickness = sourcePolyline.Thickness
                };

                foreach (Vertex2D sourceVertex in sourcePolyline.Vertices)
                {
                    newPolyline.Vertices.Add(
                        new Vertex2D(
                            new XYZ(
                                sourceVertex.Location.X,
                                sourceVertex.Location.Y,
                                sourceVertex.Location.Z
                            )
                        )
                        {
                            Bulge = sourceVertex.Bulge,
                            CurveTangent = sourceVertex.CurveTangent,
                            EndWidth = sourceVertex.EndWidth,
                            Flags = sourceVertex.Flags,
                            Id = sourceVertex.Id,
                            StartWidth = sourceVertex.StartWidth
                        }
                    );
                }

                newEntity = newPolyline;
                break;
            }

            default:
                return null;
        }

        CopyCleanEntityProperties(
            sourceEntity,
            newEntity,
            targetDocument
        );

        return newEntity;
    }

    private static void CopyCleanEntityProperties(
        Entity sourceEntity,
        Entity targetEntity,
        CadDocument targetDocument
    )
    {
        targetEntity.Layer = GetOrCreateCleanLayer(
            sourceEntity.Layer,
            targetDocument
        );
        targetEntity.LineType = GetOrCreateCleanLineType(
            sourceEntity.LineType,
            targetDocument
        );
        targetEntity.Color = sourceEntity.Color;
        targetEntity.LineTypeScale = sourceEntity.LineTypeScale;
        targetEntity.LineWeight = sourceEntity.LineWeight;
        targetEntity.Transparency = sourceEntity.Transparency;
        targetEntity.IsInvisible = false;
    }

    private static Layer GetOrCreateCleanLayer(
        Layer sourceLayer,
        CadDocument targetDocument
    )
    {
        if (targetDocument.Layers.TryGetValue(
            sourceLayer.Name,
            out Layer targetLayer
        ))
        {
            CopyScalarTableEntryProperties(sourceLayer, targetLayer);
            return targetLayer;
        }

        Layer clonedLayer = (Layer)sourceLayer.Clone();
        RemoveExtendedDictionaryFromClone(clonedLayer);
        targetDocument.Layers.Add(clonedLayer);
        return clonedLayer;
    }

    private static LineType GetOrCreateCleanLineType(
        LineType sourceLineType,
        CadDocument targetDocument
    )
    {
        if (targetDocument.LineTypes.TryGetValue(
            sourceLineType.Name,
            out LineType targetLineType
        ))
        {
            CopyScalarTableEntryProperties(
                sourceLineType,
                targetLineType
            );
            return targetLineType;
        }

        LineType clonedLineType =
            (LineType)sourceLineType.Clone();

        RemoveExtendedDictionaryFromClone(clonedLineType);
        targetDocument.LineTypes.Add(clonedLineType);
        return clonedLineType;
    }

    /// <summary>
    /// AC1015 새 문서에 ACadSharp가 자동으로 넣는 최신 버전용 기본
    /// 객체를 제거한다. 현재 변환 대상에는 TABLE, MATERIAL 지정,
    /// 주석 축척 또는 MLEADER가 없으므로 도면 형상에는 영향을 주지 않는다.
    /// </summary>
    private static void RemoveModernDefaultObjects(
        CadDocument document
    )
    {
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

    private static void RemoveGeneratedViewports(
        CadDocument document
    )
    {
        foreach (BlockRecord block in document.BlockRecords)
        {
            List<Viewport> viewports = block.Entities
                .OfType<Viewport>()
                .ToList();

            foreach (Viewport viewport in viewports)
            {
                block.Entities.Remove(viewport);
            }
        }
    }

    /// <summary>
    /// 원본의 선종류, 문자 스타일, 치수 스타일을 새 문서에 먼저 만든다.
    /// 기본 Standard처럼 삭제할 수 없는 동명 항목은 속성을 덮어쓰고,
    /// 그 외 항목은 Clone하여 새 테이블에 등록한다.
    /// </summary>
    private static void CopySourceDrawingStyles(
        CadDocument sourceDocument,
        CadDocument targetDocument
    )
    {
        foreach (LineType sourceLineType in sourceDocument.LineTypes)
        {
            if (targetDocument.LineTypes.TryGetValue(
                sourceLineType.Name,
                out LineType targetLineType
            ))
            {
                CopyScalarTableEntryProperties(
                    sourceLineType,
                    targetLineType
                );
            }
            else
            {
                LineType clonedLineType =
                    (LineType)sourceLineType.Clone();

                RemoveExtendedDictionaryFromClone(clonedLineType);
                targetDocument.LineTypes.Add(clonedLineType);
            }
        }

        foreach (TextStyle sourceTextStyle in sourceDocument.TextStyles)
        {
            if (targetDocument.TextStyles.TryGetValue(
                sourceTextStyle.Name,
                out TextStyle targetTextStyle
            ))
            {
                CopyScalarTableEntryProperties(
                    sourceTextStyle,
                    targetTextStyle
                );
            }
            else
            {
                TextStyle clonedTextStyle =
                    (TextStyle)sourceTextStyle.Clone();

                RemoveExtendedDictionaryFromClone(clonedTextStyle);
                targetDocument.TextStyles.Add(clonedTextStyle);
            }
        }

        foreach (DimensionStyle sourceDimensionStyle in
            sourceDocument.DimensionStyles)
        {
            if (targetDocument.DimensionStyles.TryGetValue(
                sourceDimensionStyle.Name,
                out DimensionStyle targetDimensionStyle
            ))
            {
                CopyScalarTableEntryProperties(
                    sourceDimensionStyle,
                    targetDimensionStyle
                );

                ReconnectDimensionStyleReferences(
                    sourceDimensionStyle,
                    targetDimensionStyle,
                    targetDocument
                );
            }
            else
            {
                DimensionStyle clonedDimensionStyle =
                    (DimensionStyle)sourceDimensionStyle.Clone();

                RemoveExtendedDictionaryFromClone(
                    clonedDimensionStyle
                );
                ReconnectDimensionStyleReferences(
                    sourceDimensionStyle,
                    clonedDimensionStyle,
                    targetDocument
                );
                targetDocument.DimensionStyles.Add(
                    clonedDimensionStyle
                );
            }
        }
    }

    /// <summary>
    /// Handle, Owner 및 다른 CAD 객체 참조를 제외한 공개 설정값을
    /// 동명 기본 스타일에 복사한다.
    /// </summary>
    private static void CopyScalarTableEntryProperties(
        TableEntry sourceEntry,
        TableEntry targetEntry
    )
    {
        HashSet<string> excludedProperties = new(
            StringComparer.Ordinal
        )
        {
            "Document",
            "Handle",
            "Name",
            "ObjectName",
            "ObjectType",
            "Owner",
            "SubclassMarker"
        };

        foreach (PropertyInfo property in
            sourceEntry.GetType().GetProperties(
                BindingFlags.Instance | BindingFlags.Public
            ))
        {
            if (!property.CanRead ||
                !property.CanWrite ||
                property.GetIndexParameters().Length > 0 ||
                excludedProperties.Contains(property.Name) ||
                typeof(CadObject).IsAssignableFrom(
                    property.PropertyType
                ))
            {
                continue;
            }

            try
            {
                object? value = property.GetValue(sourceEntry);
                property.SetValue(targetEntry, value);
            }
            catch
            {
                // 버전별 계산 속성이나 유효 범위가 다른 값은 건너뛰고
                // 나머지 스타일 설정을 계속 복사한다.
            }
        }
    }

    private static void ReconnectDimensionStyleReferences(
        DimensionStyle sourceStyle,
        DimensionStyle targetStyle,
        CadDocument targetDocument
    )
    {
        if (sourceStyle.Style != null &&
            targetDocument.TextStyles.TryGetValue(
                sourceStyle.Style.Name,
                out TextStyle textStyle
            ))
        {
            targetStyle.Style = textStyle;
        }

        targetStyle.LineType = ResolveLineType(
            sourceStyle.LineType,
            targetDocument
        );
        targetStyle.LineTypeExt1 = ResolveLineType(
            sourceStyle.LineTypeExt1,
            targetDocument
        );
        targetStyle.LineTypeExt2 = ResolveLineType(
            sourceStyle.LineTypeExt2,
            targetDocument
        );

        targetStyle.LeaderArrow = ResolveDimensionArrowBlock(
            sourceStyle.LeaderArrow,
            targetDocument
        );
        targetStyle.ArrowBlock = ResolveDimensionArrowBlock(
            sourceStyle.ArrowBlock,
            targetDocument
        );
        targetStyle.DimArrow1 = ResolveDimensionArrowBlock(
            sourceStyle.DimArrow1,
            targetDocument
        );
        targetStyle.DimArrow2 = ResolveDimensionArrowBlock(
            sourceStyle.DimArrow2,
            targetDocument
        );
    }

    private static LineType? ResolveLineType(
        LineType? sourceLineType,
        CadDocument targetDocument
    )
    {
        if (sourceLineType == null)
        {
            return null;
        }

        return targetDocument.LineTypes.TryGetValue(
            sourceLineType.Name,
            out LineType targetLineType
        )
            ? targetLineType
            : null;
    }

    private static BlockRecord? ResolveDimensionArrowBlock(
        BlockRecord? sourceBlock,
        CadDocument targetDocument
    )
    {
        if (sourceBlock == null)
        {
            return null;
        }

        if (targetDocument.BlockRecords.TryGetValue(
            sourceBlock.Name,
            out BlockRecord targetBlock
        ))
        {
            return targetBlock;
        }

        BlockRecord clonedBlock =
            (BlockRecord)sourceBlock.Clone();

        RemoveExtendedDictionaryFromClone(clonedBlock);

        foreach (Entity entity in clonedBlock.Entities)
        {
            RemoveExtendedDictionaryFromClone(entity);
        }

        targetDocument.BlockRecords.Add(clonedBlock);
        return clonedBlock;
    }

    /// <summary>
    /// 원본의 모든 Paper Space Layout을 새 문서에 재구성한다.
    /// 기본 *Paper_Space Layout은 새 문서의 기본 Layout을 재사용하고,
    /// 나머지는 각각 새 Layout과 BlockRecord로 생성한다.
    /// </summary>
    private static void CopyPaperSpaceLayouts(
        CadDocument sourceDocument,
        CadDocument targetDocument,
        List<string> skippedEntityTypes
    )
    {
        if (sourceDocument.Layouts == null ||
            targetDocument.Layouts == null)
        {
            return;
        }

        List<Layout> sourcePaperLayouts =
            sourceDocument.Layouts
                .Where(layout => layout.IsPaperSpace)
                .OrderBy(layout => layout.TabOrder)
                .ToList();

        if (sourcePaperLayouts.Count == 0)
        {
            return;
        }

        Layout sourcePrimaryLayout =
            sourcePaperLayouts.FirstOrDefault(layout =>
                string.Equals(
                    layout.AssociatedBlock?.Name,
                    BlockRecord.PaperSpaceName,
                    StringComparison.OrdinalIgnoreCase
                )
            ) ?? sourcePaperLayouts[0];

        Layout targetPrimaryLayout =
            targetDocument.PaperSpace.Layout
            ?? throw new Exception(
                "새 DWG의 기본 Paper Space Layout을 찾지 못했습니다."
            );

        CopySinglePaperSpaceLayout(
            sourcePrimaryLayout,
            targetPrimaryLayout,
            targetDocument,
            skippedEntityTypes,
            false
        );

        foreach (Layout sourceLayout in sourcePaperLayouts)
        {
            if (ReferenceEquals(sourceLayout, sourcePrimaryLayout))
            {
                continue;
            }

            string blockName = sourceLayout.AssociatedBlock?.Name
                ?? throw new Exception(
                    $"Layout '{sourceLayout.Name}'의 Paper Space 블록을 찾지 못했습니다."
                );

            if (targetDocument.BlockRecords.Contains(blockName))
            {
                throw new Exception(
                    $"Layout '{sourceLayout.Name}'의 블록 이름이 중복됩니다: " +
                    blockName
                );
            }

            Layout targetLayout = new(
                sourceLayout.Name,
                blockName
            );

            CopySinglePaperSpaceLayout(
                sourceLayout,
                targetLayout,
                targetDocument,
                skippedEntityTypes,
                true
            );
        }
    }

    private static void CopySinglePaperSpaceLayout(
        Layout sourceLayout,
        Layout targetLayout,
        CadDocument targetDocument,
        List<string> skippedEntityTypes,
        bool addLayoutToDocument
    )
    {
        CopyWritableLayoutProperties(
            sourceLayout,
            targetLayout
        );

        RemoveExtendedDictionaryFromClone(targetLayout);
        RemoveExtendedDictionaryFromClone(
            targetLayout.AssociatedBlock
        );

        targetLayout.AssociatedBlock.Entities.Clear();

        foreach (Entity sourceEntity in
            sourceLayout.AssociatedBlock.Entities)
        {
            if (!IsSupportedCleanOutputEntity(sourceEntity))
            {
                skippedEntityTypes.Add(
                    $"Layout {sourceLayout.Name}: {sourceEntity.ObjectName}"
                );
                continue;
            }

            Entity clonedEntity =
                (Entity)sourceEntity.Clone();

            RemoveExtendedDictionaryFromClone(clonedEntity);
            targetLayout.AssociatedBlock.Entities.Add(clonedEntity);
        }

        if (addLayoutToDocument)
        {
            targetDocument.Layouts.Add(targetLayout);
        }

        foreach (Dimension dimension in
            targetLayout.AssociatedBlock.Entities.OfType<Dimension>())
        {
            dimension.UpdateBlock();
        }

        RestoreLastActiveLayoutViewport(
            sourceLayout,
            targetLayout
        );
    }

    /// <summary>
    /// Layout과 PlotSettings의 단순 설정값만 복사한다.
    /// 문서·Owner·Block·Viewport·UCS 참조는 새 문서에서 다시 연결한다.
    /// </summary>
    private static void CopyWritableLayoutProperties(
        Layout sourceLayout,
        Layout targetLayout
    )
    {
        HashSet<string> excludedProperties = new(
            StringComparer.Ordinal
        )
        {
            "AssociatedBlock",
            "BaseUCS",
            "Document",
            "Handle",
            "IsPaperSpace",
            "LastActiveViewport",
            "ObjectName",
            "ObjectType",
            "Owner",
            "PaperViewport",
            "SubclassMarker",
            "UCS",
            "Viewports"
        };

        foreach (PropertyInfo property in
            typeof(Layout).GetProperties(
                BindingFlags.Instance | BindingFlags.Public
            ))
        {
            if (!property.CanRead ||
                !property.CanWrite ||
                property.GetIndexParameters().Length > 0 ||
                excludedProperties.Contains(property.Name))
            {
                continue;
            }

            try
            {
                object? value = property.GetValue(sourceLayout);
                property.SetValue(targetLayout, value);
            }
            catch
            {
                // 라이브러리 버전에 따라 읽기 전용에 가까운 계산 속성이
                // 포함될 수 있으므로 복사 가능한 Layout 설정만 유지한다.
            }
        }
    }

    private static void RestoreLastActiveLayoutViewport(
        Layout sourceLayout,
        Layout targetLayout
    )
    {
        List<Viewport> sourceViewports =
            sourceLayout.Viewports?.ToList()
            ?? new List<Viewport>();
        List<Viewport> targetViewports =
            targetLayout.Viewports?.ToList()
            ?? new List<Viewport>();

        if (targetViewports.Count == 0)
        {
            return;
        }

        int sourceIndex = sourceLayout.LastActiveViewport == null
            ? 0
            : sourceViewports.FindIndex(viewport =>
                ReferenceEquals(
                    viewport,
                    sourceLayout.LastActiveViewport
                ) ||
                viewport.Handle ==
                    sourceLayout.LastActiveViewport.Handle
            );

        if (sourceIndex < 0 || sourceIndex >= targetViewports.Count)
        {
            sourceIndex = 0;
        }

        FieldInfo? lastViewportField =
            typeof(Layout).GetField(
                "_lastViewport",
                BindingFlags.Instance | BindingFlags.NonPublic
            );

        lastViewportField?.SetValue(
            targetLayout,
            targetViewports[sourceIndex]
        );
    }

    /// <summary>
    /// 새 문서의 Model Space 범위와 활성 뷰를 실제 객체 위치에 맞춘다.
    /// 활성 뷰 속성은 ACadSharp 버전에 따라 이름/노출 방식이 달라질 수
    /// 있어, 존재하는 속성만 반영하고 없어도 저장 자체는 계속한다.
    /// </summary>
    private static void UpdateCleanDocumentDisplayBounds(
        CadDocument document
    )
    {
        bool hasBounds = false;
        double minX = 0.0;
        double minY = 0.0;
        double minZ = 0.0;
        double maxX = 0.0;
        double maxY = 0.0;
        double maxZ = 0.0;

        foreach (Entity entity in document.Entities)
        {
            try
            {
                var box = entity.GetBoundingBox();

                if (!double.IsFinite(box.Min.X) ||
                    !double.IsFinite(box.Min.Y) ||
                    !double.IsFinite(box.Min.Z) ||
                    !double.IsFinite(box.Max.X) ||
                    !double.IsFinite(box.Max.Y) ||
                    !double.IsFinite(box.Max.Z))
                {
                    continue;
                }

                if (!hasBounds)
                {
                    minX = box.Min.X;
                    minY = box.Min.Y;
                    minZ = box.Min.Z;
                    maxX = box.Max.X;
                    maxY = box.Max.Y;
                    maxZ = box.Max.Z;
                    hasBounds = true;
                    continue;
                }

                minX = Math.Min(minX, box.Min.X);
                minY = Math.Min(minY, box.Min.Y);
                minZ = Math.Min(minZ, box.Min.Z);
                maxX = Math.Max(maxX, box.Max.X);
                maxY = Math.Max(maxY, box.Max.Y);
                maxZ = Math.Max(maxZ, box.Max.Z);
            }
            catch
            {
                // 일부 객체가 바운딩박스를 지원하지 않아도 다른 객체의
                // 유효한 범위로 초기 화면을 구성한다.
            }
        }

        if (!hasBounds)
        {
            return;
        }

        document.Header.ModelSpaceExtMin =
            new XYZ(minX, minY, minZ);
        document.Header.ModelSpaceExtMax =
            new XYZ(maxX, maxY, maxZ);

        double width = Math.Max(maxX - minX, 1.0);
        double height = Math.Max(maxY - minY, 1.0);
        double centerX = (minX + maxX) / 2.0;
        double centerY = (minY + maxY) / 2.0;

        UpdateActiveModelView(
            document,
            centerX,
            centerY,
            width * 1.10,
            height * 1.10
        );
    }

    private static void UpdateActiveModelView(
        CadDocument document,
        double centerX,
        double centerY,
        double viewWidth,
        double viewHeight
    )
    {
        if (!document.VPorts.TryGetValue(
            VPort.DefaultName,
            out VPort activeVPort
        ))
        {
            return;
        }

        // VPORT 테이블 레코드의 실제 중심 속성은 ViewCenter가 아니라
        // Center다. 중심·높이·비율을 한 번에 맞춰 AutoCAD가 *Active
        // 레코드를 다시 만들 필요가 없도록 한다.
        activeVPort.Center = new XY(centerX, centerY);
        activeVPort.ViewHeight = viewHeight;
        activeVPort.AspectRatio = viewWidth / viewHeight;

        // 새 CadDocument의 기본값은 Grid 표시가 켜져 있으므로, 원본처럼
        // 파일을 열었을 때 F7을 누르지 않아도 그리드가 보이지 않게 한다.
        activeVPort.ShowGrid = false;
    }

    private static void SetWritablePropertyIfCompatible(
        object target,
        string propertyName,
        object value
    )
    {
        PropertyInfo? property = target.GetType().GetProperty(
            propertyName,
            BindingFlags.Instance | BindingFlags.Public
        );

        if (property?.CanWrite == true &&
            property.PropertyType.IsInstanceOfType(value))
        {
            property.SetValue(target, value);
        }
    }

    /// <summary>
    /// 현재 프로그램이 읽고 이동·크기 변경할 수 있는 출력 객체만 허용한다.
    /// 지원하지 않는 Proxy, Hatch, Underlay 등을 그대로 복사하지 않아
    /// 원본의 잘못된 외부 참조가 새 DWG에 유입되는 것을 막는다.
    /// </summary>
    private static bool IsSupportedCleanOutputEntity(
        Entity entity
    )
    {
        return entity is Line or
            Arc or
            Circle or
            LwPolyline or
            Polyline2D or
            TextEntity or
            MText or
            Dimension or
            Insert;
    }

    /// <summary>
    /// ACadSharp의 CadObject.Clone()이 함께 복제하는 XDictionary를 제거한다.
    /// 해당 속성의 setter가 internal이므로 private 필드를 안전하게 찾아
    /// 존재할 때만 비운다. 라이브러리 구현이 달라 필드가 없으면 건너뛴다.
    /// </summary>
    private static void RemoveExtendedDictionaryFromClone(
        CadObject clonedObject
    )
    {
        FieldInfo? dictionaryField = typeof(CadObject).GetField(
            "_xdictionary",
            BindingFlags.Instance | BindingFlags.NonPublic
        );

        dictionaryField?.SetValue(clonedObject, null);

        if (clonedObject is Dimension dimension &&
            dimension.Block != null)
        {
            dictionaryField?.SetValue(dimension.Block, null);

            foreach (Entity blockEntity in dimension.Block.Entities)
            {
                dictionaryField?.SetValue(blockEntity, null);
            }
        }

        if (clonedObject is Insert insert &&
            insert.Block != null)
        {
            dictionaryField?.SetValue(insert.Block, null);

            foreach (Entity blockEntity in insert.Block.Entities)
            {
                dictionaryField?.SetValue(blockEntity, null);
            }
        }
    }

    private static string GetAvailableOutputPath(string desiredPath)
    {
        if (!File.Exists(desiredPath))
        {
            return desiredPath;
        }

        string directory =
            Path.GetDirectoryName(desiredPath) ?? string.Empty;
        string fileName =
            Path.GetFileNameWithoutExtension(desiredPath);
        string extension = Path.GetExtension(desiredPath);

        for (int number = 1; ; number++)
        {
            string candidatePath = Path.Combine(
                directory,
                $"{fileName} ({number}){extension}"
            );

            if (!File.Exists(candidatePath))
            {
                return candidatePath;
            }
        }
    }

    /// <summary>
    /// 저장 전에 중복 객체와 대표적인 잘못된 좌표를 검사한다.
    /// </summary>
    private static void ValidateEntitiesBeforeSave(
        CadDocument document
    )
    {
        HashSet<Entity> seen = new();

        foreach (Entity entity in document.Entities)
        {
            if (!seen.Add(entity))
            {
                throw new Exception(
                    "같은 Entity 객체가 중복 등록되어 있습니다. " +
                    $"Handle={entity.Handle}, Type={entity.ObjectName}"
                );
            }

            switch (entity)
            {
                case Line line:
                    ValidateFinitePoint(
                        line.StartPoint.X,
                        line.StartPoint.Y,
                        line.StartPoint.Z,
                        entity,
                        "LINE 시작점"
                    );
                    ValidateFinitePoint(
                        line.EndPoint.X,
                        line.EndPoint.Y,
                        line.EndPoint.Z,
                        entity,
                        "LINE 끝점"
                    );
                    break;

                case Arc arc:
                    ValidateFinitePoint(
                        arc.Center.X,
                        arc.Center.Y,
                        arc.Center.Z,
                        entity,
                        "ARC 중심"
                    );

                    if (!double.IsFinite(arc.Radius) ||
                        arc.Radius <= 0.0)
                    {
                        throw new Exception(
                            "잘못된 ARC 반지름입니다. " +
                            $"Handle={arc.Handle}, Radius={arc.Radius}"
                        );
                    }
                    break;

                case Circle circle:
                    ValidateFinitePoint(
                        circle.Center.X,
                        circle.Center.Y,
                        circle.Center.Z,
                        entity,
                        "CIRCLE 중심"
                    );

                    if (!double.IsFinite(circle.Radius) ||
                        circle.Radius <= 0.0)
                    {
                        throw new Exception(
                            "잘못된 CIRCLE 반지름입니다. " +
                            $"Handle={circle.Handle}, Radius={circle.Radius}"
                        );
                    }
                    break;

                case LwPolyline polyline:
                    if (polyline.Vertices.Count < 2)
                    {
                        throw new Exception(
                            "꼭짓점이 부족한 LWPOLYLINE입니다. " +
                            $"Handle={polyline.Handle}, " +
                            $"Vertices={polyline.Vertices.Count}"
                        );
                    }

                    foreach (var vertex in polyline.Vertices)
                    {
                        if (!double.IsFinite(vertex.Location.X) ||
                            !double.IsFinite(vertex.Location.Y) ||
                            !double.IsFinite(vertex.Bulge))
                        {
                            throw new Exception(
                                "잘못된 LWPOLYLINE 좌표입니다. " +
                                $"Handle={polyline.Handle}"
                            );
                        }
                    }
                    break;
            }
        }
    }

    private static void ValidateFinitePoint(
        double x,
        double y,
        double z,
        Entity entity,
        string pointName
    )
    {
        if (double.IsFinite(x) &&
            double.IsFinite(y) &&
            double.IsFinite(z))
        {
            return;
        }

        throw new Exception(
            $"{pointName} 좌표가 잘못되었습니다. " +
            $"Handle={entity.Handle}, " +
            $"Point=({x}, {y}, {z})"
        );
    }

    internal sealed class DrawingData
    {
        public required CadDocument Document { get; init; }
        public required string Version { get; init; }
        public int LayerCount { get; init; }
        public int BlockCount { get; init; }
        public int EntityCount { get; init; }
        public required List<EntityData> Entities { get; init; }
    }

    private sealed class RecognizedPanelContext
    {
        public string LayoutName { get; init; } = string.Empty;
        public int Sequence { get; init; }
        public required List<PanelGroup> PanelGroups { get; init; }
    }

    /// <summary>
    /// 원본 CAD 객체와 탐색에 사용할 좌표 정보를 함께 보관한다.
    /// 좌표 값은 DWG를 처음 읽은 시점의 값이다.
    /// 도형을 수정한 후 최신 값이 필요하면 CreateEntityData를 다시 호출하거나
    /// 실제 Entity의 GetBoundingBox를 사용한다.
    /// </summary>
    internal sealed class EntityData
    {
        public required Entity Entity { get; init; }
        public required string ObjectName { get; init; }
        public required string Handle { get; init; }
        public required string LayerName { get; init; }
        public short ColorIndex { get; init; }

        public bool IsClosed { get; set; }
        public List<PointData> Vertices { get; set; } = new();

        public double StartX { get; set; }
        public double StartY { get; set; }
        public double StartZ { get; set; }

        public double EndX { get; set; }
        public double EndY { get; set; }
        public double EndZ { get; set; }

        public double CenterX { get; set; }
        public double CenterY { get; set; }
        public double CenterZ { get; set; }

        public double Radius { get; set; }
        public double Diameter { get; set; }
        public double StartAngle { get; set; }
        public double EndAngle { get; set; }

        public string TextValue { get; set; } = string.Empty;
        public string BlockName { get; set; } = string.Empty;

        public double InsertX { get; set; }
        public double InsertY { get; set; }
        public double InsertZ { get; set; }

        public double FirstPointX { get; set; }
        public double FirstPointY { get; set; }
        public double FirstPointZ { get; set; }

        public double SecondPointX { get; set; }
        public double SecondPointY { get; set; }
        public double SecondPointZ { get; set; }

        public double DefinitionPointX { get; set; }
        public double DefinitionPointY { get; set; }
        public double DefinitionPointZ { get; set; }

        public double TextPositionX { get; set; }
        public double TextPositionY { get; set; }
        public double TextPositionZ { get; set; }

        public bool HasBoundingBox { get; set; }

        public double MinX { get; set; }
        public double MinY { get; set; }
        public double MinZ { get; set; }

        public double MaxX { get; set; }
        public double MaxY { get; set; }
        public double MaxZ { get; set; }

        public double Width { get; set; }
        public double Height { get; set; }
        public double Depth { get; set; }

        public double CenterBoxX { get; set; }
        public double CenterBoxY { get; set; }
        public double CenterBoxZ { get; set; }
    }

    internal enum ThicknessPanelDirection
    {
        None,
        Horizontal,
        Vertical
    }

    internal sealed class PanelGroup
    {
        public int Number { get; set; }
        public required EntityData BasePolyline { get; set; }
        public double SearchMargin { get; init; }
        public double SearchMinX { get; init; }
        public double SearchMinY { get; init; }
        public double SearchMaxX { get; init; }
        public double SearchMaxY { get; init; }
        public required List<EntityData> Entities { get; init; }

        // 두께 패널은 선택 사항이다. 조건에 맞지 않으면 false/None 상태를 유지한다.
        public bool IsThicknessPanel { get; set; }
        public ThicknessPanelDirection ThicknessDirection { get; set; }
        public double AspectRatio { get; set; }
    }

    internal sealed class ChiguCircleBoltBinding
    {
        public required PanelGroup Panel { get; init; }
        public required EntityData ChiguCircle { get; init; }
        public required EntityData BoltHoleCircle { get; init; }
    }

    internal enum DimensionDirection
    {
        Unknown,
        Horizontal,
        Vertical
    }

    internal sealed class DimensionValueInfo
    {
        public required EntityData Dimension { get; init; }
        public double Value { get; init; }
        public DimensionDirection Direction { get; init; }
    }

    internal sealed class CurrentDimensionValues
    {
        public double Width { get; init; }
        public double Height { get; init; }
        public double? Thickness { get; init; }
        public required PanelGroup SourcePanel { get; init; }
        public required DimensionValueInfo WidthDimension { get; init; }
        public required DimensionValueInfo HeightDimension { get; init; }
        public PanelGroup? ThicknessPanel { get; init; }
        public DimensionValueInfo? ThicknessDimension { get; init; }
    }

    internal sealed class ResizeInput
    {
        public double TargetWidth { get; init; }
        public double TargetHeight { get; init; }
        public double? TargetThickness { get; init; }
    }

    internal sealed class PointData
    {
        public double X { get; init; }
        public double Y { get; init; }
        public double Z { get; init; }
        public double Bulge { get; init; }
    }

    private static bool IsNonSquarePolylineSearchCandidate(
        EntityData panelBase
    )
    {
        // 각 후보 폴리선의 DWG 최초 로드 시점 크기를 사용한다.
        double width = panelBase.Width;
        double height = panelBase.Height;

        if (width <= 0.000001 || height <= 0.000001)
        {
            return false;
        }

        // 이 함수는 패널 탐색 순서를 위한 후보 선별에만 사용한다.
        // 최종 두께 패널 판정과 방향 결정에는 이 값을 사용하지 않는다.
        double normalizedWidth = Math.Round(
            width,
            6,
            MidpointRounding.AwayFromZero
        );
        double normalizedHeight = Math.Round(
            height,
            6,
            MidpointRounding.AwayFromZero
        );

        return normalizedWidth != normalizedHeight;
    }
}
