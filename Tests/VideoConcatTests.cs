using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FreneticUtilities.FreneticToolkit;
using Newtonsoft.Json.Linq;
using SwarmUI.Builtin_ComfyUIBackend;
using SwarmUI.Text2Image;
using SwarmUI.Utils;
using Xunit;

namespace VideoConcat.Tests;

internal static class TestSetup
{
    private static readonly object InitLock = new();
    private static bool Initialized = false;
    public static T2IRegisteredParam<T2IModel> ExtensionModelParam;

    public static void EnsureCoreParams()
    {
        lock (InitLock)
        {
            if (Initialized)
            {
                return;
            }
            SpecialTools.Internationalize();
            if (T2IParamTypes.Model is null)
            {
                T2IParamTypes.RegisterDefaults();
            }
            ComfyUIBackendExtension.RefinerUpscaleMethod ??= T2IParamTypes.Register<string>(new(
                "Refiner Upscale Method", "Test stub", "pixel-lanczos", FeatureFlag: "comfyui"));
            ExtensionModelParam ??= T2IParamTypes.Register<T2IModel>(new(
                "VideoConcat Test Extension Model", "Test stub", "", FeatureFlag: "video"));
            Initialized = true;
        }
    }

    public static WorkflowGenerator NewGenerator(T2IParamInput input = null)
    {
        EnsureCoreParams();
        return new WorkflowGenerator()
        {
            Workflow = [],
            UserInput = input ?? new T2IParamInput(null)
        };
    }
}

public class SnapH3GuideFramesTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(4, 0)]
    [InlineData(5, 5)]
    [InlineData(21, 5)]
    [InlineData(22, 22)]
    [InlineData(38, 22)]
    [InlineData(39, 39)]
    public void SnapsDownToClipLength(int frames, int expected)
    {
        Assert.Equal(expected, VideoConcatenator.SnapH3GuideFrames(frames));
    }
}

public class ParseDurationsTests
{
    [Fact]
    public void EmptyString_ReturnsEmpty()
    {
        int[] result = VideoConcatExtension.ParseDurations("");
        Assert.Empty(result);
    }

    [Fact]
    public void NullString_ReturnsEmpty()
    {
        int[] result = VideoConcatExtension.ParseDurations(null);
        Assert.Empty(result);
    }

    [Fact]
    public void SingleValue_ReturnsSingle()
    {
        int[] result = VideoConcatExtension.ParseDurations("25");
        Assert.Equal(new int[] { 25 }, result);
    }

    [Fact]
    public void CommaSeparated_ReturnsMultiple()
    {
        int[] result = VideoConcatExtension.ParseDurations("25,30,25");
        Assert.Equal(new int[] { 25, 30, 25 }, result);
    }

    [Fact]
    public void SpaceSeparated_ReturnsMultiple()
    {
        int[] result = VideoConcatExtension.ParseDurations("25 30 25");
        Assert.Equal(new int[] { 25, 30, 25 }, result);
    }

    [Fact]
    public void MixedSeparators_ReturnsMultiple()
    {
        int[] result = VideoConcatExtension.ParseDurations("25, 30\t25");
        Assert.Equal(new int[] { 25, 30, 25 }, result);
    }

    [Fact]
    public void IgnoresZero()
    {
        int[] result = VideoConcatExtension.ParseDurations("25,0,30");
        Assert.Equal(new int[] { 25, 30 }, result);
    }

    [Fact]
    public void IgnoresNegative()
    {
        int[] result = VideoConcatExtension.ParseDurations("25,-5,30");
        Assert.Equal(new int[] { 25, 30 }, result);
    }

    [Fact]
    public void IgnoresNonNumeric()
    {
        int[] result = VideoConcatExtension.ParseDurations("25,abc,30");
        Assert.Equal(new int[] { 25, 30 }, result);
    }

    [Fact]
    public void TrailingComma_IgnoresEmpty()
    {
        int[] result = VideoConcatExtension.ParseDurations("25,30,");
        Assert.Equal(new int[] { 25, 30 }, result);
    }

    [Fact]
    public void LeadingComma_IgnoresEmpty()
    {
        int[] result = VideoConcatExtension.ParseDurations(",25,30");
        Assert.Equal(new int[] { 25, 30 }, result);
    }

    [Fact]
    public void WhitespaceOnly_ReturnsEmpty()
    {
        int[] result = VideoConcatExtension.ParseDurations("   ");
        Assert.Empty(result);
    }

    [Fact]
    public void IgnoresOversizedDuration()
    {
        int[] result = VideoConcatExtension.ParseDurations("25,999999,30");
        Assert.Equal(new int[] { 25, 30 }, result);
    }
}

public class ParsePromptsTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("|||   |||")]
    public void EmptyOrWhitespace_ReturnsEmpty(string input)
    {
        Assert.Empty(VideoConcatExtension.ParsePrompts(input));
    }

    [Fact]
    public void SplitsTrimsAndDropsBlankEntries()
    {
        string[] result = VideoConcatExtension.ParsePrompts("  first  |||   |||  second  ");
        Assert.Equal(new string[] { "first", "second" }, result);
    }
}

public class GetValidTransitionFramesTests
{
    [Theory]
    [InlineData(12, 13)]
    [InlineData(8, 9)]
    [InlineData(16, 17)]
    [InlineData(5, 5)]
    [InlineData(9, 9)]
    [InlineData(13, 13)]
    [InlineData(4, 5)]
    [InlineData(1, 5)]
    [InlineData(20, 21)]
    public void Wan21_AdjustsTo4nPlus1(int input, int expected)
    {
        int result = VideoConcatenator.GetValidTransitionFrames(input, "wan-21");
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData(12, 13)]
    [InlineData(8, 9)]
    public void Wan22_AdjustsTo4nPlus1(int input, int expected)
    {
        int result = VideoConcatenator.GetValidTransitionFrames(input, "wan-22");
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData(12)]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(1)]
    [InlineData(60)]
    public void NonWanModels_NoAdjustment(int input)
    {
        int result = VideoConcatenator.GetValidTransitionFrames(input, "ltx-video");
        Assert.Equal(input, result);
    }

    [Theory]
    [InlineData(12)]
    [InlineData(8)]
    public void EmptyCompat_NoAdjustment(int input)
    {
        int result = VideoConcatenator.GetValidTransitionFrames(input, "");
        Assert.Equal(input, result);
    }
}

public class CaptionModelsParseTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("None")]
    [InlineData("None///Disabled")]
    [InlineData("unknown/model")]
    [InlineData("ollama/")]
    [InlineData("/model")]
    [InlineData("ollama")]
    public void InvalidOrNone_ReturnsNull(string input)
    {
        Assert.Null(CaptionModels.Parse(input));
    }

    [Fact]
    public void OllamaWithLabelSuffix_StripsLabelAndParses()
    {
        CaptionModels.Selection sel = CaptionModels.Parse("ollama/qwen3-vl:8b///Ollama: qwen3-vl:8b");
        Assert.NotNull(sel);
        Assert.Equal("ollama", sel.Backend);
        Assert.Equal("qwen3-vl:8b", sel.Model);
        Assert.Equal(CaptionModels.OllamaUrl, sel.ServerUrl);
    }

    [Fact]
    public void LlamaCppWithNestedSlashes_PreservesModelPath()
    {
        CaptionModels.Selection sel = CaptionModels.Parse("llamacpp/org/Qwen2.5-VL-7B.gguf///llama.cpp: Qwen2.5");
        Assert.NotNull(sel);
        Assert.Equal("llamacpp", sel.Backend);
        Assert.Equal("org/Qwen2.5-VL-7B.gguf", sel.Model);
        Assert.Equal(CaptionModels.LlamaCppUrl, sel.ServerUrl);
    }
}

public class SupportsDirectI2VContinuationTests
{
    internal static T2IModel MakeModel(string classId, T2IModelCompatClass compatClass)
    {
        return new T2IModel(null, "", "model.safetensors", "test-model")
        {
            ModelClass = new T2IModelClass()
            {
                ID = classId,
                CompatClass = compatClass
            }
        };
    }

    [Fact]
    public void NullModel_ReturnsFalse()
    {
        Assert.False(VideoConcatenator.SupportsDirectI2VContinuation(null));
    }

    [Theory]
    [InlineData("lightricks-ltx-video")]
    [InlineData("lightricks-ltx-video-2-3")]
    [InlineData("minimax-h3")]
    [InlineData("hunyuan-video-1_5")]
    [InlineData("wan-2_2-ti2v-5b")]
    public void UnifiedT2VAndI2VModels_ReturnTrue(string classId)
    {
        T2IModelCompatClass compat = classId switch
        {
            "lightricks-ltx-video" => T2IModelClassSorter.CompatLtxv,
            "lightricks-ltx-video-2-3" => T2IModelClassSorter.CompatLtxv2,
            "minimax-h3" => T2IModelClassSorter.CompatMiniMaxH3,
            "hunyuan-video-1_5" => T2IModelClassSorter.CompatHunyuanVideo1_5,
            _ => T2IModelClassSorter.CompatWan22_5b
        };
        Assert.True(VideoConcatenator.SupportsDirectI2VContinuation(MakeModel(classId, compat)));
    }

    [Fact]
    public void T2VOnlyModels_ReturnFalse()
    {
        Assert.False(VideoConcatenator.SupportsDirectI2VContinuation(MakeModel("hunyuan-video", T2IModelClassSorter.CompatHunyuanVideo)));
        Assert.False(VideoConcatenator.SupportsDirectI2VContinuation(MakeModel("wan-2_1-text2video-14b", T2IModelClassSorter.CompatWan21_14b)));
        Assert.False(VideoConcatenator.SupportsDirectI2VContinuation(MakeModel("nvidia-cosmos-1-7b-text2world", T2IModelClassSorter.CompatCosmos)));
        Assert.False(VideoConcatenator.SupportsDirectI2VContinuation(MakeModel("stable-diffusion-xl-v1-base", T2IModelClassSorter.CompatSdxl)));
    }

    [Fact]
    public void DedicatedI2VModels_ReturnTrue()
    {
        Assert.True(VideoConcatenator.SupportsDirectI2VContinuation(MakeModel("hunyuan-video-i2v", T2IModelClassSorter.CompatHunyuanVideo)));
        Assert.True(VideoConcatenator.SupportsDirectI2VContinuation(MakeModel("wan-2_1-image2video-14b", T2IModelClassSorter.CompatWan21_14b)));
        Assert.True(VideoConcatenator.SupportsDirectI2VContinuation(MakeModel("nvidia-cosmos-1-7b-video2world", T2IModelClassSorter.CompatCosmos)));
    }
}

public class UsesMultiFrameStartAndSupportsEndImageTests
{
    [Fact]
    public void UsesMultiFrameStart_MatchesWanFamiliesOnly()
    {
        Assert.True(VideoConcatenator.UsesMultiFrameStart(SupportsDirectI2VContinuationTests.MakeModel("wan-2_1-image2video-14b", T2IModelClassSorter.CompatWan21_14b)));
        Assert.True(VideoConcatenator.UsesMultiFrameStart(SupportsDirectI2VContinuationTests.MakeModel("wan-2_1-image2video-1_3b", T2IModelClassSorter.CompatWan21_1_3b)));
        Assert.True(VideoConcatenator.UsesMultiFrameStart(SupportsDirectI2VContinuationTests.MakeModel("wan-2_2-image2video-14b", T2IModelClassSorter.CompatWan21_14b)));
        Assert.True(VideoConcatenator.UsesMultiFrameStart(SupportsDirectI2VContinuationTests.MakeModel("wan-2_2-ti2v-5b", T2IModelClassSorter.CompatWan22_5b)));

        Assert.False(VideoConcatenator.UsesMultiFrameStart(SupportsDirectI2VContinuationTests.MakeModel("lightricks-ltx-video", T2IModelClassSorter.CompatLtxv)));
        Assert.False(VideoConcatenator.UsesMultiFrameStart(SupportsDirectI2VContinuationTests.MakeModel("lightricks-ltx-video-2-3", T2IModelClassSorter.CompatLtxv2)));
        Assert.False(VideoConcatenator.UsesMultiFrameStart(SupportsDirectI2VContinuationTests.MakeModel("minimax-h3", T2IModelClassSorter.CompatMiniMaxH3)));
        Assert.False(VideoConcatenator.UsesMultiFrameStart(SupportsDirectI2VContinuationTests.MakeModel("hunyuan-video-1_5", T2IModelClassSorter.CompatHunyuanVideo1_5)));
        Assert.False(VideoConcatenator.UsesMultiFrameStart(null));
    }

    [Fact]
    public void SupportsEndImage_MatchesExpectedModels()
    {
        Assert.True(VideoConcatenator.SupportsEndImage(SupportsDirectI2VContinuationTests.MakeModel("lightricks-ltx-video", T2IModelClassSorter.CompatLtxv)));
        Assert.True(VideoConcatenator.SupportsEndImage(SupportsDirectI2VContinuationTests.MakeModel("lightricks-ltx-video-2-3", T2IModelClassSorter.CompatLtxv2)));
        Assert.True(VideoConcatenator.SupportsEndImage(SupportsDirectI2VContinuationTests.MakeModel("minimax-h3", T2IModelClassSorter.CompatMiniMaxH3)));
        Assert.True(VideoConcatenator.SupportsEndImage(SupportsDirectI2VContinuationTests.MakeModel("wan-2_1-image2video-14b", T2IModelClassSorter.CompatWan21_14b)));
        Assert.True(VideoConcatenator.SupportsEndImage(SupportsDirectI2VContinuationTests.MakeModel("wan-2_1-image2video-1_3b", T2IModelClassSorter.CompatWan21_1_3b)));
        Assert.True(VideoConcatenator.SupportsEndImage(SupportsDirectI2VContinuationTests.MakeModel("wan-2_2-image2video-14b", T2IModelClassSorter.CompatWan21_14b)));

        Assert.False(VideoConcatenator.SupportsEndImage(SupportsDirectI2VContinuationTests.MakeModel("wan-2_2-ti2v-5b", T2IModelClassSorter.CompatWan22_5b)));
        Assert.False(VideoConcatenator.SupportsEndImage(SupportsDirectI2VContinuationTests.MakeModel("hunyuan-video-1_5", T2IModelClassSorter.CompatHunyuanVideo1_5)));
        Assert.False(VideoConcatenator.SupportsEndImage(null));
    }
}

public class ResolveContinuationModelTests
{
    [Fact]
    public void UnifiedT2VModel_WithoutExtensionModel_ReusesMainModel()
    {
        TestSetup.EnsureCoreParams();
        T2IModel h3 = SupportsDirectI2VContinuationTests.MakeModel("minimax-h3", T2IModelClassSorter.CompatMiniMaxH3);
        T2IParamInput input = new(null);
        input.Set(T2IParamTypes.Model, h3);

        VideoConcatenator.ContinuationModelInfo info = VideoConcatenator.ResolveContinuationModel(input, TestSetup.ExtensionModelParam);
        Assert.Same(h3, info.ContinuationModel);
        Assert.True(info.IsText2Video);
    }

    [Fact]
    public void T2VOnlyModel_WithoutExtensionModel_Throws()
    {
        TestSetup.EnsureCoreParams();
        T2IModel wanT2V = SupportsDirectI2VContinuationTests.MakeModel("wan-2_1-text2video-14b", T2IModelClassSorter.CompatWan21_14b);
        T2IParamInput input = new(null);
        input.Set(T2IParamTypes.Model, wanT2V);

        Assert.Throws<SwarmUserErrorException>(() =>
            VideoConcatenator.ResolveContinuationModel(input, TestSetup.ExtensionModelParam));
    }

    [Fact]
    public void T2VOnlyModel_WithExtensionModel_UsesExtensionModel()
    {
        TestSetup.EnsureCoreParams();
        T2IModel wanT2V = SupportsDirectI2VContinuationTests.MakeModel("wan-2_1-text2video-14b", T2IModelClassSorter.CompatWan21_14b);
        T2IModel wanI2V = SupportsDirectI2VContinuationTests.MakeModel("wan-2_1-image2video-14b", T2IModelClassSorter.CompatWan21_14b);
        T2IParamInput input = new(null);
        input.Set(T2IParamTypes.Model, wanT2V);
        input.Set(TestSetup.ExtensionModelParam, wanI2V);

        VideoConcatenator.ContinuationModelInfo info = VideoConcatenator.ResolveContinuationModel(input, TestSetup.ExtensionModelParam);
        Assert.Same(wanI2V, info.ContinuationModel);
        Assert.True(info.IsText2Video);
    }

    [Fact]
    public void Image2VideoMode_UsesVideoModel()
    {
        TestSetup.EnsureCoreParams();
        T2IModel sdxl = SupportsDirectI2VContinuationTests.MakeModel("stable-diffusion-xl-v1-base", T2IModelClassSorter.CompatSdxl);
        T2IModel ltx = SupportsDirectI2VContinuationTests.MakeModel("lightricks-ltx-video", T2IModelClassSorter.CompatLtxv);
        T2IParamInput input = new(null);
        input.Set(T2IParamTypes.Model, sdxl);
        input.Set(T2IParamTypes.VideoModel, ltx);

        VideoConcatenator.ContinuationModelInfo info = VideoConcatenator.ResolveContinuationModel(input, TestSetup.ExtensionModelParam);
        Assert.Same(ltx, info.ContinuationModel);
        Assert.False(info.IsText2Video);
    }

    [Fact]
    public void NoVideoOrExtensionModel_Throws()
    {
        TestSetup.EnsureCoreParams();
        T2IModel sdxl = SupportsDirectI2VContinuationTests.MakeModel("stable-diffusion-xl-v1-base", T2IModelClassSorter.CompatSdxl);
        T2IParamInput input = new(null);
        input.Set(T2IParamTypes.Model, sdxl);

        Assert.Throws<SwarmUserErrorException>(() =>
            VideoConcatenator.ResolveContinuationModel(input, TestSetup.ExtensionModelParam));
    }
}

public class ConcatenateAudioChunksGraphTests
{
    [Fact]
    public void IncludeOverlap_EmitsAudioConcat()
    {
        WorkflowGenerator g = TestSetup.NewGenerator();
        VideoConcatenator concat = new VideoConcatenator(g)
            .SetFrameMode("include_overlap")
            .SetAudioCrossfade(true, 8);

        JArray outRef = concat.ConcatenateAudioChunks([new JArray("1", 0), new JArray("2", 0)], 24);
        JObject node = (JObject)g.Workflow[$"{outRef[0]}"];
        Assert.Equal("AudioConcat", $"{node["class_type"]}");
        Assert.Equal("after", $"{node["inputs"]["direction"]}");
    }

    [Fact]
    public void ExcludeOverlap_CrossfadeDisabled_EmitsHardCutWithOverlapTrim()
    {
        WorkflowGenerator g = TestSetup.NewGenerator();
        VideoConcatenator concat = new VideoConcatenator(g)
            .SetFrameMode("exclude_overlap")
            .SetAudioCrossfade(false, 8);

        JArray outRef = concat.ConcatenateAudioChunks([new JArray("1", 0), new JArray("2", 0)], 24);
        JObject node = (JObject)g.Workflow[$"{outRef[0]}"];
        Assert.Equal("AudioCrossFade", $"{node["class_type"]}");
        Assert.Equal(1, node["inputs"]["crossfade_samples"].Value<int>());
        Assert.Equal(0.0, node["inputs"]["crossfade_seconds"].Value<double>(), 6);
        Assert.Equal(1.0 / 24.0, node["inputs"]["trim_b_seconds"].Value<double>(), 6);
    }

    [Fact]
    public void ExcludeOverlap_ZeroFps_FallsBackTo24WithoutInfinity()
    {
        WorkflowGenerator g = TestSetup.NewGenerator();
        VideoConcatenator concat = new VideoConcatenator(g)
            .SetFrameMode("exclude_overlap")
            .SetAudioCrossfade(true, 1);

        JArray outRef = concat.ConcatenateAudioChunks([new JArray("1", 0), new JArray("2", 0)], 0);
        JObject node = (JObject)g.Workflow[$"{outRef[0]}"];
        double crossfadeSec = node["inputs"]["crossfade_seconds"].Value<double>();
        Assert.Equal(1.0 / 24.0, crossfadeSec, 6);
        Assert.False(double.IsInfinity(crossfadeSec) || double.IsNaN(crossfadeSec));
    }
}

public class ConcatenateVideoChunksGraphTests
{
    [Fact]
    public void ExcludeAndIncludeOverlap_ComputeTotalFramesAndNodes()
    {
        WorkflowGenerator g1 = TestSetup.NewGenerator();
        List<WGNodeData> chunks1 =
        [
            new WGNodeData(["1", 0], g1, WGNodeData.DT_VIDEO, null) { Frames = 25 },
            new WGNodeData(["2", 0], g1, WGNodeData.DT_VIDEO, null) { Frames = 30 },
            new WGNodeData(["3", 0], g1, WGNodeData.DT_VIDEO, null) { Frames = 20 },
        ];
        VideoConcatenator concat1 = new VideoConcatenator(g1)
            .SetFrameMode("exclude_overlap")
            .SetTransitionMode("fade_to_black")
            .SetTemporalBlending(true, 0.5);

        JArray out1 = concat1.ConcatenateVideoChunks(chunks1, out int total1);
        Assert.Equal(25 + 30 - 1 + 20 - 1, total1);
        Assert.Equal("VideoCrossFadeTransition", $"{g1.Workflow[$"{out1[0]}"]["class_type"]}");
        Assert.False(g1.Workflow[$"{out1[0]}"]["inputs"]["include_overlap"].Value<bool>());

        WorkflowGenerator g2 = TestSetup.NewGenerator();
        List<WGNodeData> chunks2 =
        [
            new WGNodeData(["1", 0], g2, WGNodeData.DT_VIDEO, null) { Frames = 25 },
            new WGNodeData(["2", 0], g2, WGNodeData.DT_VIDEO, null) { Frames = 30 },
        ];
        VideoConcatenator concat2 = new VideoConcatenator(g2).SetFrameMode("include_overlap");
        JArray out2 = concat2.ConcatenateVideoChunks(chunks2, out int total2);
        Assert.Equal(55, total2);
        Assert.True(g2.Workflow[$"{out2[0]}"]["inputs"]["include_overlap"].Value<bool>());
    }
}

public class ReplaceH3KeyframesWithGuideGraphTests
{
    [Fact]
    public void RewiresSamplerRemovesKeyframeNodesAndPreservesFirstBaseCond()
    {
        WorkflowGenerator g = TestSetup.NewGenerator();
        HashSet<string> nodesBefore = [];
        g.Workflow["10"] = new JObject()
        {
            ["class_type"] = "SwarmMiniMaxH3AddKeyframes",
            ["inputs"] = new JObject()
            {
                ["vae"] = new JArray("1", 0),
                ["latent"] = new JArray("2", 0),
                ["conditioning"] = new JArray("3", 0),
                ["first_frame"] = new JArray("4", 0),
            }
        };
        g.Workflow["11"] = new JObject()
        {
            ["class_type"] = "SwarmMiniMaxH3AddKeyframes",
            ["inputs"] = new JObject()
            {
                ["vae"] = new JArray("1", 0),
                ["latent"] = new JArray("2", 0),
                ["conditioning"] = new JArray("9", 0),
                ["first_frame"] = new JArray("4", 0),
            }
        };
        g.Workflow["12"] = new JObject()
        {
            ["class_type"] = "KSampler",
            ["inputs"] = new JObject()
            {
                ["positive"] = new JArray("10", 0),
            }
        };
        g.Workflow["13"] = new JObject()
        {
            ["class_type"] = "KSampler",
            ["inputs"] = new JObject()
            {
                ["positive"] = new JArray("11", 0),
            }
        };

        WorkflowGenerator.ImageToVideoGenInfo genInfo = new() { Generator = g };
        VideoConcatenator concat = new(g);
        JArray baseCond = concat.ReplaceH3KeyframesWithGuide(genInfo, nodesBefore, new JArray("50", 0));

        Assert.False(g.Workflow.ContainsKey("10"));
        Assert.False(g.Workflow.ContainsKey("11"));
        Assert.Equal("3", $"{baseCond[0]}");

        string newPos12 = $"{g.Workflow["12"]["inputs"]["positive"][0]}";
        string newPos13 = $"{g.Workflow["13"]["inputs"]["positive"][0]}";
        Assert.Equal("MiniMaxH3AddGuide", $"{g.Workflow[newPos12]["class_type"]}");
        Assert.Equal("3", $"{g.Workflow[newPos12]["inputs"]["positive"][0]}");
        Assert.Equal("MiniMaxH3AddGuide", $"{g.Workflow[newPos13]["class_type"]}");
        Assert.Equal("9", $"{g.Workflow[newPos13]["inputs"]["positive"][0]}");
        Assert.Equal(0, g.Workflow[newPos12]["inputs"]["frame_idx"].Value<int>());
    }
}

public class ResolveContinuationRefineTests
{
    [Fact]
    public void NonT2VOrMissingUpscale_ReturnsNull()
    {
        TestSetup.EnsureCoreParams();
        T2IModel h3 = SupportsDirectI2VContinuationTests.MakeModel("minimax-h3", T2IModelClassSorter.CompatMiniMaxH3);
        T2IParamInput input = new(null);
        input.Set(T2IParamTypes.Model, h3);
        input.Set(T2IParamTypes.RefinerMethod, "PostApply");
        input.Set(T2IParamTypes.RefinerControl, 0.5);
        input.Set(T2IParamTypes.RefinerUpscale, 1.5);
        input.Set(ComfyUIBackendExtension.RefinerUpscaleMethod, "latentmodel-upscaler.safetensors");

        VideoConcatenator concat = new(TestSetup.NewGenerator(input));
        Assert.Null(concat.ResolveContinuationRefine(h3, isText2Video: false));

        input.Set(T2IParamTypes.RefinerUpscale, 1.0);
        Assert.Null(concat.ResolveContinuationRefine(h3, isText2Video: true));

        input.Set(T2IParamTypes.RefinerUpscale, 1.5);
        input.Set(ComfyUIBackendExtension.RefinerUpscaleMethod, "pixel-lanczos");
        Assert.Null(concat.ResolveContinuationRefine(h3, isText2Video: true));
    }

    [Fact]
    public void MiniMaxH3AndLtxv2_AlignTo32And16()
    {
        TestSetup.EnsureCoreParams();
        T2IModel h3 = SupportsDirectI2VContinuationTests.MakeModel("minimax-h3", T2IModelClassSorter.CompatMiniMaxH3);
        T2IParamInput inputH3 = new(null);
        inputH3.Set(T2IParamTypes.Model, h3);
        inputH3.Set(T2IParamTypes.Width, 832);
        inputH3.Set(T2IParamTypes.Height, 480);
        inputH3.Set(T2IParamTypes.RefinerMethod, "PostApply");
        inputH3.Set(T2IParamTypes.RefinerControl, 0.5);
        inputH3.Set(T2IParamTypes.RefinerUpscale, 1.5);
        inputH3.Set(T2IParamTypes.RefinerSteps, 20, sectionId: T2IParamInput.SectionID_Refiner);
        inputH3.Set(ComfyUIBackendExtension.RefinerUpscaleMethod, "latentmodel-h3_up.safetensors");

        VideoConcatenator.ContinuationRefineInfo infoH3 = new VideoConcatenator(TestSetup.NewGenerator(inputH3))
            .ResolveContinuationRefine(h3, isText2Video: true);
        Assert.NotNull(infoH3);
        Assert.Equal("h3_up.safetensors", infoH3.UpscaleModel);
        Assert.Equal(0, infoH3.Width % 32);
        Assert.Equal(0, infoH3.Height % 32);
        Assert.Equal(10, infoH3.StartStep);

        T2IModel ltx2 = SupportsDirectI2VContinuationTests.MakeModel("lightricks-ltx-video-2-3", T2IModelClassSorter.CompatLtxv2);
        T2IParamInput inputLtx = new(null);
        inputLtx.Set(T2IParamTypes.Model, ltx2);
        inputLtx.Set(T2IParamTypes.Width, 768);
        inputLtx.Set(T2IParamTypes.Height, 512);
        inputLtx.Set(T2IParamTypes.RefinerMethod, "StepSwapNoisy");
        inputLtx.Set(T2IParamTypes.RefinerControl, 0.4);
        inputLtx.Set(T2IParamTypes.RefinerUpscale, 1.5);
        inputLtx.Set(T2IParamTypes.RefinerSteps, 10, sectionId: T2IParamInput.SectionID_Refiner);
        inputLtx.Set(ComfyUIBackendExtension.RefinerUpscaleMethod, "latentmodel-ltx2_up.safetensors");

        VideoConcatenator.ContinuationRefineInfo infoLtx = new VideoConcatenator(TestSetup.NewGenerator(inputLtx))
            .ResolveContinuationRefine(ltx2, isText2Video: true);
        Assert.NotNull(infoLtx);
        Assert.Equal(0, infoLtx.Width % 16);
        Assert.Equal(0, infoLtx.Height % 16);
        Assert.False(infoLtx.AddNoise);
    }
}

public class CaptionModelsListTests
{
    [Fact]
    public void FiltersVisionModels_HandlesPartialFailures_AndCachesResults()
    {
        Func<string, CancellationToken, Task<JObject>> origFetcher = CaptionModels.JsonFetcher;
        int fetchCalls = 0;
        try
        {
            CaptionModels.ResetCache();
            CaptionModels.JsonFetcher = (url, _) =>
            {
                Interlocked.Increment(ref fetchCalls);
                if (url.Contains("11434"))
                {
                    return Task.FromResult(JObject.Parse("""
                        {
                          "models": [
                            { "name": "qwen3-vl:8b", "capabilities": ["completion", "vision"] },
                            { "name": "llama3.2:latest", "capabilities": ["completion"] },
                            { "name": "   ", "capabilities": ["vision"] }
                          ]
                        }
                        """));
                }
                return Task.FromResult(JObject.Parse("""
                    {
                      "data": [
                        { "id": "vl-ok.gguf", "status": { "args": ["-m", "vl-ok.gguf", "--mmproj", "mm.gguf"] } },
                        { "id": "text-only.gguf", "status": { "args": ["-m", "text-only.gguf"] } },
                        { "id": "", "status": { "args": ["--mmproj"] } }
                      ]
                    }
                    """));
            };

            List<string> first = CaptionModels.List();
            Assert.Equal(["None", "ollama/qwen3-vl:8b///Ollama: qwen3-vl:8b", "llamacpp/vl-ok.gguf///llama.cpp: vl-ok.gguf"], first);
            Assert.Equal(2, fetchCalls);

            // Second call hits 30s cache without extra fetches.
            List<string> cached = CaptionModels.List();
            Assert.Equal(first, cached);
            Assert.Equal(2, fetchCalls);

            // Failure on one backend still returns the other backend's models.
            CaptionModels.ResetCache();
            CaptionModels.JsonFetcher = (url, _) =>
            {
                if (url.Contains("11434"))
                {
                    throw new InvalidOperationException("offline");
                }
                return Task.FromResult(JObject.Parse("""{"data":[{"id":"solo.gguf"}]}"""));
            };
            List<string> partial = CaptionModels.List();
            Assert.Equal(["None", "llamacpp/solo.gguf///llama.cpp: solo.gguf"], partial);
        }
        finally
        {
            CaptionModels.JsonFetcher = origFetcher;
            CaptionModels.ResetCache();
        }
    }
}