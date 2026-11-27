using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using SwarmUI.Builtin_ComfyUIBackend;
using SwarmUI.Text2Image;
using SwarmUI.Utils;

namespace VideoConcat;

public class VideoConcatenator
{
    public record ContinuationModelInfo(T2IModel ContinuationModel, bool IsText2Video);

    /// <summary>Returns true when a Text2Video base model natively supports Image2Video continuation without requiring a separate Extension Model.</summary>
    public static bool SupportsDirectI2VContinuation(T2IModel model) =>
        VideoModelCapabilities.SupportsDirectI2VContinuation(model);

    public static ContinuationModelInfo ResolveContinuationModel(T2IParamInput userInput, T2IRegisteredParam<T2IModel> extensionModelParam) =>
        VideoModelCapabilities.ResolveContinuationModel(userInput, extensionModelParam);

    private readonly WorkflowGenerator _generator;
    private readonly ContinuationRefiner _refiner;
    private ContinuationModelInfo _resolvedModelInfo;
    private JArray _sections;
    private string[] _sectionPrompts;
    private int _transitionFrames = 12;
    /// <summary>Frames of the previous section that the continuation reproduces at its start (see <see cref="UsesMultiFrameStart"/>).</summary>
    private int _overlapFrames = 1;
    private string _transitionMode = "crossfade";
    private string _frameMode = "exclude_overlap";
    private bool _enableColorMatch = true;
    private double _colorStrength = 0.5;
    private bool _enableTemporalBlend = true;
    private double _temporalStrength = 0.5;
    private bool _enableAudioCrossfade = true;
    private int _audioCrossfadeFrames = 8;
    private bool _enableRTXUpscale = false;
    private bool _enableAutoCaption = false;
    private CaptionModels.Selection _captionModel;
    private string _captionInstruction = "";
    /// <summary>Image the last section ends on, or null when the last section ends freely.</summary>
    private Image _finalEndImage = null;
    private JArray _cachedFinalEndImagePath = null;
    /// <summary>Frames of the previous section anchored at the start of each MiniMax H3 continuation, or 0 to anchor a single frame.</summary>
    private int _h3GuideFrames = 0;

    public VideoConcatenator(WorkflowGenerator generator)
    {
        _generator = generator;
        _refiner = new ContinuationRefiner(generator, LoadFinalEndImage, AddH3Guides);
    }

    public VideoConcatenator SetContinuationModel(ContinuationModelInfo modelInfo)
    {
        _resolvedModelInfo = modelInfo;
        return this;
    }

    public VideoConcatenator SetSections(JArray sections, string[] sectionPrompts)
    {
        _sections = sections;
        _sectionPrompts = sectionPrompts ?? [];
        return this;
    }

    public VideoConcatenator SetFinalEndImage(Image image)
    {
        _finalEndImage = image;
        _cachedFinalEndImagePath = null;
        return this;
    }

    public VideoConcatenator SetH3GuideFrames(int frames)
    {
        _h3GuideFrames = SnapH3GuideFrames(frames);
        return this;
    }

    public VideoConcatenator SetTransitionFrames(int frames)
    {
        _transitionFrames = frames;
        return this;
    }

    public VideoConcatenator SetTransitionMode(string mode)
    {
        _transitionMode = mode ?? "crossfade";
        return this;
    }

    public VideoConcatenator SetFrameMode(string mode)
    {
        _frameMode = mode ?? "exclude_overlap";
        return this;
    }

    public VideoConcatenator SetColorMatching(bool enabled, double strength)
    {
        _enableColorMatch = enabled;
        _colorStrength = strength;
        return this;
    }

    public VideoConcatenator SetTemporalBlending(bool enabled, double strength)
    {
        _enableTemporalBlend = enabled;
        _temporalStrength = strength;
        return this;
    }

    public VideoConcatenator SetAudioCrossfade(bool enabled, int frames)
    {
        _enableAudioCrossfade = enabled;
        _audioCrossfadeFrames = frames;
        return this;
    }

    public VideoConcatenator SetRTXUpscale(bool enabled)
    {
        _enableRTXUpscale = enabled;
        return this;
    }

    public VideoConcatenator SetAutoCaption(bool enabled, CaptionModels.Selection model, string instruction)
    {
        _enableAutoCaption = enabled && model is not null;
        _captionModel = model;
        _captionInstruction = instruction ?? "";
        return this;
    }

    public void Concatenate()
    {
        if (_sections == null || _sections.Count < 2)
        {
            return;
        }

        ContinuationModelInfo modelInfo = _resolvedModelInfo ?? ResolveContinuationModel(_generator.UserInput, VideoConcatExtension.VideoConcatExtensionModel);
        T2IModel continuationModel = modelInfo.ContinuationModel;
        bool isText2Video = modelInfo.IsText2Video;

        T2IModel mainModel = _generator.UserInput.Get(T2IParamTypes.Model, null);
        T2IModel videoModel = _generator.UserInput.Get(T2IParamTypes.VideoModel, null);
        T2IModel extensionModel = _generator.UserInput.Get(VideoConcatExtension.VideoConcatExtensionModel, null);
        
        Logs.Debug($"[VideoConcat] isText2Video={isText2Video}, mainModel={mainModel?.Name ?? "null"}, videoModel={videoModel?.Name ?? "null"}, extensionModel={extensionModel?.Name ?? "null"}");
        
        if (isText2Video)
        {
            Logs.Debug($"[VideoConcat] Text2Video mode (main={mainModel.Name}): using Extension Model '{continuationModel.Name}' for continuations");
        }
        else if (extensionModel != null)
        {
            Logs.Debug($"[VideoConcat] Image2Video mode: using Extension Model '{extensionModel.Name}' for continuations");
        }
        else
        {
            Logs.Debug($"[VideoConcat] Image2Video mode: using Video Model '{videoModel.Name}' for all sections");
        }

        _transitionFrames = GetValidTransitionFrames(_transitionFrames, continuationModel);
        // Most I2V models are conditioned on a single start image only (core's FixMediaLen keeps frame 0 of the input),
        // so the continuation re-creates exactly one frame of the previous section. Feeding them the last N frames made the
        // continuation start from the N-th last frame, and the crossfade then blended two diverging motions (ghosting + jump).
        _overlapFrames = UsesMultiFrameStart(continuationModel) ? _transitionFrames : 1;
        if (_h3GuideFrames > 0)
        {
            if (UsesH3Guide(continuationModel))
            {
                // The anchored clip makes the continuation re-create these frames, so they are a real overlap to crossfade.
                _overlapFrames = _h3GuideFrames;
            }
            else
            {
                Logs.Warning($"[VideoConcat] 'H3 Guide Frames' only applies to MiniMax H3, ignored for '{continuationModel.Name}'");
            }
        }
        Logs.Debug($"[VideoConcat] Overlap frames per seam: {_overlapFrames} (multi-frame start={UsesMultiFrameStart(continuationModel)})");
        if (_frameMode == "include_overlap" && _overlapFrames > 1)
        {
            // The overlap frames re-create the end of the previous section, so keeping them would play those frames twice (a visible jump back in time).
            Logs.Warning($"[VideoConcat] Frame Mode 'include_overlap' would replay {_overlapFrames} frames at each join, using 'exclude_overlap'");
            _frameMode = "exclude_overlap";
        }

        WGNodeData currentMedia = _generator.CurrentMedia;
        Logs.Debug($"[VideoConcat] CurrentMedia: DataType={currentMedia.DataType}, Frames={currentMedia.Frames}, Width={currentMedia.Width}, Height={currentMedia.Height}, Path={currentMedia.Path?[0] ?? "null"}");
        
        if (currentMedia.Frames == null || currentMedia.Frames < 1)
        {
            Logs.Warning("[VideoConcat] CurrentMedia has no video frames - VideoConcat should run after video generation");
            return;
        }

        // Get frames from appropriate parameter based on mode
        int? baseFrames = null;
        int? baseFps = null;
        
        if (isText2Video)
        {
            // Text2Video uses Text2VideoFrames
            baseFrames = _generator.UserInput.TryGet(T2IParamTypes.Text2VideoFrames, out int t2vFrames) ? t2vFrames : null;
            baseFps = _generator.UserInput.TryGet(T2IParamTypes.VideoFPS, out int t2vFps) ? t2vFps : null;
        }
        else
        {
            // Image2Video uses VideoFrames
            baseFrames = _generator.UserInput.TryGet(T2IParamTypes.VideoFrames, out int i2vFrames) ? i2vFrames : null;
            baseFps = _generator.UserInput.TryGet(T2IParamTypes.VideoFPS, out int i2vFps) ? i2vFps : null;
        }
        
        // Read CFG: the user sets it globally as CFGScale, and it applies to video generation.
        // Try VideoCFG first (explicit override), then fall back to global CFGScale.
        double? baseCfg = _generator.UserInput.GetNullable(T2IParamTypes.VideoCFG, T2IParamInput.SectionID_Video);
        if (baseCfg == null)
        {
            // Get the effective CFGScale value (includes global/base inheritance)
            baseCfg = _generator.UserInput.GetNullable(T2IParamTypes.CFGScale);
        }
        
        // Get steps: for Text2Video use base Steps, for Image2Video use VideoSteps
        int baseSteps;
        if (isText2Video)
        {
            baseSteps = _generator.UserInput.Get(T2IParamTypes.Steps, 20);
        }
        else
        {
            baseSteps = _generator.UserInput.GetNullable(T2IParamTypes.Steps, T2IParamInput.SectionID_Video, false) 
                ?? _generator.UserInput.Get(T2IParamTypes.VideoSteps, 20, sectionId: T2IParamInput.SectionID_Video);
        }
        string negPrompt = _generator.UserInput.Get(T2IParamTypes.NegativePrompt, "");
        long baseSeed = _generator.UserInput.Get(T2IParamTypes.Seed);

        Logs.Debug($"[VideoConcat] baseSteps={baseSteps}, baseCfg={baseCfg}, baseFrames={baseFrames}, baseFps={baseFps}, isText2Video={isText2Video}");

        if (isText2Video && mainModel != null && continuationModel.Name == mainModel.Name
            && !_generator.NodeHelpers.ContainsKey($"modelloader_{continuationModel.Name}_image2video")
            && _generator.NodeHelpers.TryGetValue($"modelloader_{mainModel.Name}_Base", out string baseModelHelper))
        {
            // Reuse the Base T2V loader graph (including LoRAs, SageAttention, compile) for I2V continuations.
            _generator.NodeHelpers[$"modelloader_{continuationModel.Name}_image2video"] = baseModelHelper;
        }

        // With a Refiner latent-model upscale the first section was generated at the base resolution and then upscaled +
        // refined, so continuations do the same instead of running all their steps at the upscaled resolution.
        ContinuationRefineInfo refine = ResolveContinuationRefine(continuationModel, isText2Video);
        JToken widthArr;
        JToken heightArr;
        if (refine is not null)
        {
            widthArr = refine.BaseWidth;
            heightArr = refine.BaseHeight;
            Logs.Debug($"[VideoConcat] Refiner latent upscale on continuations: base {refine.BaseWidth}x{refine.BaseHeight} -> {refine.Width}x{refine.Height}, refine steps {refine.StartStep}-{refine.Steps}");
        }
        else
        {
            widthArr = GetWidthNode();
            heightArr = GetHeightNode();
        }

        WGNodeData previousVideo = currentMedia;
        List<WGNodeData> videoChunks = [currentMedia];
        List<JArray> audioChunks = [];
        
        WGNodeData audioVae = _generator.CurrentAudioVae;
        TryAppendDecodedAudio(currentMedia, audioVae, audioChunks);
        
        // FPS can be a node reference (eg. loaded/extended video), so never cast it directly.
        int? rawFps = baseFps ?? currentMedia.GetRawFPS();
        int? videoFps = rawFps is > 0 ? rawFps : null;

        // Use the actual frame count of the first video as the default for continuations
        // This ensures all sections match the duration of video 1 even if the parameter differs
        int firstVideoFrames = currentMedia.Frames ?? baseFrames ?? 25;
        if (_sections[0] is JObject firstSection && firstSection["duration_frames"]?.Value<int>() is int requestedFirstFrames && requestedFirstFrames != firstVideoFrames)
        {
            Logs.Warning($"[VideoConcat] Section 1 duration ({requestedFirstFrames}) in 'Section Durations' is ignored because video 1 was already generated with {firstVideoFrames} frames (use 'Video Frames' or 'Text2Video Frames' for video 1).");
        }
        Logs.Info($"[VideoConcat] Starting continuation of {_sections.Count} sections (video 1: {firstVideoFrames} frames, autoCaption={_enableAutoCaption})");
        
        for (int i = 1; i < _sections.Count; i++)
        {
            JObject section = _sections[i] as JObject;
            int frames = section["duration_frames"]?.Value<int>() ?? firstVideoFrames;
            int promptIndex = i - 1;
            string prompt = promptIndex < _sectionPrompts.Length && !string.IsNullOrEmpty(_sectionPrompts[promptIndex]) 
                ? _sectionPrompts[promptIndex] 
                : _generator.UserInput.Get(T2IParamTypes.Prompt, "");
            long sectionSeed = baseSeed + i + 1000;
            double? sectionCfg = baseCfg;
            int sectionSteps = baseSteps;
            Image sectionEndImage = i == _sections.Count - 1 ? _finalEndImage : null;

            Logs.Debug($"[VideoConcat] Section {i}: frames={frames}, prompt='{prompt.Substring(0, Math.Min(50, prompt.Length))}...', steps={sectionSteps}, seed={sectionSeed}, autoCaption={_enableAutoCaption}");

            JArray lastFrame = _enableAutoCaption ? ExtractLastFrames(previousVideo.Path, 1) : null;

            WGNodeData newVideo = GenerateContinuationSection(
                continuationModel, previousVideo, frames, videoFps ?? 24, sectionSteps, sectionCfg,
                widthArr, heightArr, prompt, negPrompt, sectionSeed, i, refine, sectionEndImage, lastFrame
            );

            Logs.Debug($"[VideoConcat] Section {i} generated{(_enableAutoCaption ? " with auto-caption" : "")}: Frames={newVideo.Frames}, DataType={newVideo.DataType}");
            videoChunks.Add(newVideo);
            TryAppendDecodedAudio(newVideo, audioVae, audioChunks);
            previousVideo = newVideo;
        }

        if (_enableColorMatch && videoChunks.Count > 1)
        {
            // The first '_overlapFrames' of each section re-create the last frames of the previous one, so their color
            // difference is pure drift. Correct the whole section with that constant offset (it used to decay back to the
            // section's own colors right after the seam, which made the color jump visible a few frames later).
            for (int i = 1; i < videoChunks.Count; i++)
            {
                WGNodeData previousChunk = videoChunks[i - 1];
                WGNodeData currentChunk = videoChunks[i];
                JArray refFrames = ExtractLastFrames(previousChunk.Path, _overlapFrames);
                // A constant correction would pull the last frame away from the Final End Image, so it fades out instead.
                string colorMode = i == videoChunks.Count - 1 && _finalEndImage is not null ? "fade_out" : "constant";
                JArray colorMatched = ApplyColorMatching(currentChunk.Path, refFrames, _colorStrength, _overlapFrames, colorMode);
                videoChunks[i] = currentChunk.WithPath(colorMatched);
            }
        }

        JArray concatenatedVideo = ConcatenateVideoChunks(videoChunks, out int totalFrames);

        // Apply RTX Video Super Resolution before final save (optional, expensive)
        if (_enableRTXUpscale)
        {
            // Evict diffusion models and flush PyTorch's CUDA caching allocator before launching TensorRT/nvvfx,
            // because nvvfx.VideoSuperRes allocates VRAM outside PyTorch's allocator.
            string preRtxCleanupNode = _generator.CreateNode("VideoCacheCleanup", new JObject()
            {
                ["images"] = concatenatedVideo,
                ["unload_models"] = true,
                ["free_memory"] = true,
            });
            concatenatedVideo = new JArray(preRtxCleanupNode, 0);

            JObject rtxInputs = new JObject()
            {
                ["images"] = concatenatedVideo,
                ["resize_type"] = "scale by multiplier",
                ["resize_type.scale"] = 2.0,
                ["quality"] = "ULTRA",
                ["strength"] = 1.0,
                ["image_encoding"] = "8-bit RGB"
            };
            Logs.Debug($"[VideoConcat] RTX node inputs: {rtxInputs}");
            
            string rtxNode = _generator.CreateNode("RTXVideoSuperResolution", rtxInputs);
            concatenatedVideo = new JArray(rtxNode, 0);
            Logs.Debug($"[VideoConcat] Created RTXVideoSuperResolution node: {rtxNode}");
        }
        
        WGNodeData result = currentMedia.WithPath(concatenatedVideo);
        result.Frames = totalFrames;
        result.FPS = videoFps.HasValue ? videoFps.Value : currentMedia.FPS;
        if (_enableRTXUpscale && result.Width > 0 && result.Height > 0)
        {
            result.Width = Math.Max(8, (int)Math.Round(result.Width.Value * 2.0 / 8.0, MidpointRounding.ToEven) * 8);
            result.Height = Math.Max(8, (int)Math.Round(result.Height.Value * 2.0 / 8.0, MidpointRounding.ToEven) * 8);
        }

        if (audioChunks.Count > 0)
        {
            JArray concatenatedAudio = ConcatenateAudioChunks(audioChunks, videoFps ?? 24);
            if (concatenatedAudio != null)
            {
                result.AttachedAudio = new WGNodeData(concatenatedAudio, _generator, WGNodeData.DT_AUDIO, _generator.CurrentCompat());
            }
        }

        // Unload DynamicVRAM models at the end of the pipeline: under comfy-aimdo (DynamicVRAM), ComfyUI keeps all
        // staged models (e.g. UNet + Qwen3-VL + VideoVAE + AudioVAE + Upscaler) attached in ModelVBAR/HostBuffer across
        // runs unless mm.unload_all_models() is called explicitly, which degrades subsequent runs. Unloading only
        // detaches VBAR/HostBuffer pin stacks (~35 ms to re-stage from Linux page cache on the next run).
        string cleanupNode = _generator.CreateNode("VideoCacheCleanup", new JObject()
        {
            ["images"] = result.Path,
            ["unload_models"] = true,
            ["free_memory"] = true,
        }, _generator.GetStableDynamicID(50000, 1));
        result = result.WithPath([cleanupNode, 0]);
        
        // Saved by the core True Final Save step (priority 100) like any other video: honors 'Video Format'
        // and avoids a duplicate output (this step used to save it itself, then the final save saved it again).
        _generator.CurrentMedia = result;
        Logs.Info($"[VideoConcat] Concatenated {_sections.Count} sections ({totalFrames} frames), cleanup node {cleanupNode}, left for the final save");
    }

    /// <summary>Decodes latent audio if required and appends its node path to <paramref name="audioChunks"/>.</summary>
    private void TryAppendDecodedAudio(WGNodeData media, WGNodeData fallbackAudioVae, List<JArray> audioChunks)
    {
        if (media?.AttachedAudio == null)
        {
            return;
        }
        WGNodeData currentAudioVae = _generator.CurrentAudioVae ?? fallbackAudioVae;
        WGNodeData sectionAudio = media.AttachedAudio;
        if (sectionAudio.DataType == WGNodeData.DT_LATENT_AUDIO && currentAudioVae != null)
        {
            sectionAudio = sectionAudio.DecodeLatents(currentAudioVae, true);
        }
        if (sectionAudio != null && sectionAudio.DataType == WGNodeData.DT_AUDIO)
        {
            audioChunks.Add(sectionAudio.Path);
        }
    }

    private WGNodeData GenerateContinuationSection(
        T2IModel videoModel,
        WGNodeData previousVideo,
        int frames,
        int fps,
        int steps,
        double? cfg,
        JToken widthArr,
        JToken heightArr,
        string prompt,
        string negPrompt,
        long seed,
        int sectionIndex,
        ContinuationRefineInfo refine,
        Image endImage,
        JArray autoCaptionLastFrame)
    {
        // Extract the last N frames of the previous video as input for continuation
        JArray partialBatch = ExtractLastFrames(previousVideo.Path, _overlapFrames);

        // Reset comfy-aimdo DynamicVRAM VBAR/HostBuffer state and free fragmented CUDA cache after the previous section's VAE decode.
        string sectionCleanupNode = _generator.CreateNode("VideoCacheCleanup", new JObject()
        {
            ["images"] = partialBatch,
            ["unload_models"] = true,
            ["free_memory"] = true,
            ["only_if_dynamic"] = true,
        }, _generator.GetStableDynamicID(50000, sectionIndex + 1));
        partialBatch = [sectionCleanupNode, 0];

        T2IModel videoSwapModel = _generator.UserInput.Get(T2IParamTypes.VideoSwapModel, null);
        double swapPercent = _generator.UserInput.Get(T2IParamTypes.VideoSwapPercent, 0.5);

        bool useH3Guide = _h3GuideFrames > 0 && UsesH3Guide(videoModel);
        JArray startFrames = partialBatch;
        if (useH3Guide)
        {
            if (previousVideo.Frames is not null && previousVideo.Frames < _overlapFrames)
            {
                throw new SwarmUserErrorException($"'H3 Guide Frames' ({_overlapFrames}) is longer than section {sectionIndex}'s previous video ({previousVideo.Frames} frames).");
            }
            if (WorkflowGenerator.MiniMaxH3AlignFrames(frames) <= _overlapFrames)
            {
                throw new SwarmUserErrorException($"'H3 Guide Frames' ({_overlapFrames}) must be shorter than section {sectionIndex} ({frames} frames).");
            }
            // Core conditions on the input as images, so it only gets one frame. The whole clip goes through the guide below.
            string startFrameNode = _generator.CreateNode("ImageFromBatch", new JObject()
            {
                ["image"] = partialBatch,
                ["batch_index"] = 0,
                ["length"] = 1
            });
            startFrames = [startFrameNode, 0];
        }

        WGNodeData inputForSection = previousVideo.WithPath(startFrames);
        inputForSection.Frames = frames;
        inputForSection.AttachedAudio = null;

        // Set CurrentMedia to the partial batch (last N frames of previous video)
        // This is the input for the continuation - the model will use these frames as reference
        // Frames must be set to the target duration so that EnsureHasAudioIfNeeded
        // creates LTXVEmptyLatentAudio with the correct frame count for audio generation.
        // AttachedAudio must be cleared so that EnsureHasAudioIfNeeded creates a new empty
        // audio latent for this section instead of reusing the previous section's audio
        // (which has the wrong duration).
        _generator.CurrentMedia = inputForSection;

        WorkflowGenerator.ImageToVideoGenInfo genInfo = new()
        {
            Generator = _generator,
            VideoModel = videoModel,
            VideoSwapModel = videoSwapModel,
            VideoSwapPercent = swapPercent,
            Frames = frames,
            VideoCFG = cfg,
            VideoFPS = fps,
            Width = widthArr,
            Height = heightArr,
            Prompt = prompt,
            NegativePrompt = negPrompt,
            Steps = steps,
            Seed = seed,
            BatchIndex = 0,
            BatchLen = useH3Guide ? 1 : _overlapFrames,
            ContextID = T2IParamInput.SectionID_Video,
            VideoEndImage = endImage,
            // Core's CreateImageToVideo calls FixMediaLen() (slicing CurrentMedia to 1 frame) before Wan's BatchLen slice.
            // Marking HasFixedMediaLen = true for multi-frame start models preserves all _overlapFrames frames for Wan.
            HasFixedMediaLen = UsesMultiFrameStart(videoModel)
        };

        // For LTXV1 models only, replace the standard VAE decode node with LTXVTiledVAEDecode.
        // LTXV2 already uses VAEDecodeTiled via SwarmUI's built-in DecodeLatents (IsLTXV2()),
        // so we must NOT replace it — doing so causes black output with corrupted timestamps.
        string compatClass = videoModel?.ModelClass?.CompatClass?.ID ?? "";
        bool isLTXV1 = compatClass == "lightricks-ltx-video";

        HashSet<string> nodesBefore = [.. _generator.Workflow.Properties().Select(p => p.Name)];

        _generator.CreateImageToVideo(genInfo);

        if (_enableAutoCaption)
        {
            WireAutoCaption(videoModel, genInfo, nodesBefore, autoCaptionLastFrame, prompt);
        }

        JArray h3BaseCond = useH3Guide ? ReplaceH3KeyframesWithGuide(genInfo, nodesBefore, partialBatch) : null;

        WGNodeData result = _generator.CurrentMedia;

        if (refine is not null)
        {
            result = _refiner.Apply(genInfo, result, partialBatch, refine, seed + 1, sectionIndex, h3BaseCond);
        }

        if (isLTXV1 && result.DataType == WGNodeData.DT_VIDEO && genInfo.Vae != null)
        {
            string decodeNodeId = result.Path[0]?.ToString();

            if (!string.IsNullOrEmpty(decodeNodeId))
            {
                JObject decodeNode = _generator.Workflow[decodeNodeId] as JObject;

                if (decodeNode != null)
                {
                    string nodeType = decodeNode["class_type"]?.ToString() ?? "";
                    JToken samplesInput = decodeNode["inputs"]?["samples"] ?? decodeNode["inputs"]?["latent"];

                    if (samplesInput != null && nodeType != "VAEDecodeTiled")
                    {
                        string decodeNodeId2 = _generator.CreateNode("LTXVTiledVAEDecode", new JObject()
                        {
                            ["vae"] = genInfo.Vae.Path,
                            ["latents"] = samplesInput,
                            ["horizontal_tiles"] = 1,
                            ["vertical_tiles"] = 1,
                            ["overlap"] = 1,
                            ["last_frame_fix"] = false,
                        });
                        result = result.WithPath([decodeNodeId2, 0], WGNodeData.DT_VIDEO, result.Compat);
                        _generator.CurrentMedia = result;
                        Logs.Debug($"[VideoConcat] Section {sectionIndex}: replaced VAE decode with LTXVTiledVAEDecode (nodeId={decodeNodeId2})");
                    }
                    else if (nodeType == "VAEDecodeTiled")
                    {
                        Logs.Debug($"[VideoConcat] Section {sectionIndex}: SwarmUI already uses VAEDecodeTiled, keeping it (nodeId={decodeNodeId})");
                    }
                    else
                    {
                        Logs.Warning($"[VideoConcat] Could not find samples/latents input in decode node (type={nodeType})");
                    }
                }
                else
                {
                    Logs.Warning($"[VideoConcat] Decode node '{decodeNodeId}' not found in Workflow");
                }
            }
        }

        // Ensure we have the correct frame count metadata while preserving model-aligned counts (e.g. MiniMax H3).
        result.Frames = genInfo.Frames ?? result.Frames ?? frames;
        result.FPS = fps;

        Logs.Debug($"[VideoConcat] Section {sectionIndex}: requested {frames} frames, actual {result.Frames}, result type={result.DataType}");

        return result;
    }

    /// <summary>Replaces LTXVConditioning positive inputs in the current section with a VideoAutoCaption node.</summary>
    private void WireAutoCaption(
        T2IModel continuationModel,
        WorkflowGenerator.ImageToVideoGenInfo genInfo,
        HashSet<string> nodesBefore,
        JArray lastFrame,
        string prompt)
    {
        JArray clipRef = genInfo.Clip?.Path;
        List<string> ltxvCondIds = [.. _generator.Workflow.Properties()
            .Where(p => !nodesBefore.Contains(p.Name)
                && $"{p.Value["class_type"]}" == "LTXVConditioning"
                && p.Value["inputs"] is JObject linp
                && linp.TryGetValue("positive", out JToken _))
            .Select(p => p.Name)];

        if (clipRef is null || ltxvCondIds.Count == 0)
        {
            throw new SwarmUserErrorException($"Video Concatenation 'Enable Auto Caption' only works with models that use LTXVConditioning (LTX-Video), and could not be applied to '{continuationModel.Name}'. Disable it for this model.");
        }

        JObject captionInputs = new()
        {
            ["image"] = lastFrame,
            ["prompt"] = prompt,
            ["clip"] = clipRef,
            ["backend"] = _captionModel.Backend,
            ["server_url"] = _captionModel.ServerUrl,
            ["model"] = _captionModel.Model,
            ["max_tokens"] = 256,
        };
        if (!string.IsNullOrWhiteSpace(_captionInstruction))
        {
            captionInputs["instruction"] = _captionInstruction;
        }
        string captionNode = _generator.CreateNode("VideoAutoCaption", captionInputs);
        JArray captionRef = new JArray(captionNode, 0);

        foreach (string ltxvCondId in ltxvCondIds)
        {
            (_generator.Workflow[ltxvCondId]["inputs"] as JObject)["positive"] = new JArray(captionRef);
        }
        Logs.Debug($"[VideoConcat] AutoCaption wired: {captionNode} -> LTXVConditioning [{string.Join(", ", ltxvCondIds)}]");
    }

    /// <summary>Anchors a clip (and the end image, if any) on a MiniMax H3 conditioning, returning the new conditioning.</summary>
    private JArray AddH3Guides(JArray cond, JToken vae, JToken latent, JArray guideFrames, Image endImage)
    {
        string guide = _generator.CreateNode("MiniMaxH3AddGuide", new JObject()
        {
            ["positive"] = cond,
            ["vae"] = vae,
            ["latent"] = latent,
            ["image"] = guideFrames,
            ["frame_idx"] = 0
        });
        if (endImage is null)
        {
            return [guide, 0];
        }
        string endGuide = _generator.CreateNode("MiniMaxH3AddGuide", new JObject()
        {
            ["positive"] = new JArray(guide, 0),
            ["vae"] = vae,
            ["latent"] = latent,
            ["image"] = LoadFinalEndImage(endImage),
            ["frame_idx"] = -1
        });
        return [endGuide, 0];
    }

    /// <summary>Swaps the single-frame keyframe nodes core created for this section with clip guides. Core creates the sampler in the same call, so it is rewired afterwards. Returns the conditioning without keyframes.</summary>
    internal JArray ReplaceH3KeyframesWithGuide(WorkflowGenerator.ImageToVideoGenInfo genInfo, HashSet<string> nodesBefore, JArray guideFrames)
    {
        List<JProperty> sectionNodes() => [.. _generator.Workflow.Properties().Where(p => !nodesBefore.Contains(p.Name))];
        List<string> keyframeNodes = [.. sectionNodes().Where(p => $"{p.Value["class_type"]}" == "SwarmMiniMaxH3AddKeyframes").Select(p => p.Name)];
        if (keyframeNodes.Count == 0)
        {
            throw new SwarmUserErrorException("'H3 Guide Frames' could not find the MiniMax H3 keyframes of a continuation section.");
        }
        JArray baseCond = null;
        foreach (string keyframeNode in keyframeNodes)
        {
            JObject inputs = _generator.Workflow[keyframeNode]["inputs"] as JObject;
            baseCond ??= inputs["conditioning"] as JArray;
            JArray currentCond = inputs["conditioning"] as JArray;
            JArray guided = AddH3Guides(currentCond, inputs["vae"], inputs["latent"], guideFrames, genInfo.VideoEndImage);
            foreach (JProperty node in sectionNodes())
            {
                if (node.Value["inputs"] is not JObject nodeInputs)
                {
                    continue;
                }
                foreach (JProperty input in nodeInputs.Properties().ToList())
                {
                    if (input.Value is JArray link && link.Count == 2 && $"{link[0]}" == keyframeNode)
                    {
                        input.Value = new JArray(guided[0], guided[1]);
                    }
                }
            }
            _generator.Workflow.Remove(keyframeNode);
            genInfo.PosCond = guided;
        }
        return baseCond;
    }

    /// <summary>Settings of the core Refiner's latent-model upscale, mirrored on each continuation section.</summary>
    public record ContinuationRefineInfo(string UpscaleModel, int BaseWidth, int BaseHeight, int Width, int Height, int Steps, int StartStep, double Cfg, bool AddNoise);

    /// <summary>Returns the Refiner latent-model upscale settings to mirror on continuations, or null when the first section was not refined that way.</summary>
    internal ContinuationRefineInfo ResolveContinuationRefine(T2IModel continuationModel, bool isText2Video) =>
        _refiner.Resolve(continuationModel, isText2Video);

    /// <summary>Loads the Final End Image once per concatenator instance, returning the node path of the image.</summary>
    private JArray LoadFinalEndImage(Image image)
    {
        return _cachedFinalEndImagePath ??= _generator.LoadImage(image, "${finalendimage}", false).Path;
    }

    private JArray GetWidthNode()
    {
        string node = _generator.CreateNode("SwarmImageWidth", new JObject()
        {
            ["image"] = _generator.CurrentMedia.Path
        });
        return [node, 0];
    }

    private JArray GetHeightNode()
    {
        string node = _generator.CreateNode("SwarmImageHeight", new JObject()
        {
            ["image"] = _generator.CurrentMedia.Path
        });
        return [node, 0];
    }

    private JArray ExtractLastFrames(JArray video, int frameCount)
    {
        string frameCountNode = _generator.CreateNode("SwarmCountFrames", new JObject()
        {
            ["image"] = video
        });
        JArray totalFrames = [frameCountNode, 0];

        string startIndexNode = _generator.CreateNode("SwarmIntAdd", new JObject()
        {
            ["a"] = totalFrames,
            ["b"] = -frameCount
        });

        string extractNode = _generator.CreateNode("ImageFromBatch", new JObject()
        {
            ["image"] = video,
            ["batch_index"] = new JArray(startIndexNode, 0),
            ["length"] = frameCount
        });

        return [extractNode, 0];
    }

    private JArray ApplyColorMatching(JArray currentVideo, JArray referenceVideo, double strength, int sourceFrames, string mode)
    {
        string colorMatchNode = _generator.CreateNode("VideoColorMatch", new JObject()
        {
            ["video"] = currentVideo,
            ["reference"] = referenceVideo,
            ["strength"] = strength,
            ["blend_frames"] = 0,
            ["mode"] = mode,
            ["source_frames"] = sourceFrames
        });
        return [colorMatchNode, 0];
    }

    internal JArray ConcatenateVideoChunks(List<WGNodeData> chunks, out int totalFrames)
    {
        totalFrames = 0;
        if (chunks.Count == 0)
        {
            return null;
        }
        
        if (chunks.Count == 1)
        {
            totalFrames = chunks[0].Frames ?? 0;
            return chunks[0].Path;
        }

        JArray currentVideo = chunks[0].Path;
        totalFrames = chunks[0].Frames ?? 0;

        for (int i = 1; i < chunks.Count; i++)
        {
            JArray nextVideo = chunks[i].Path;
            int nextFrames = chunks[i].Frames ?? 0;

            // Smoothing is done at the seam inside the crossfade node, where the real frame index is known
            // (a separate VideoTemporalBlend on the joined video only reached its very start and end).
            string crossfadeNode = _generator.CreateNode("VideoCrossFadeTransition", new JObject()
            {
                ["video_a"] = currentVideo,
                ["video_b"] = nextVideo,
                ["transition_frames"] = _overlapFrames,
                ["blend_mode"] = _transitionMode,
                ["include_overlap"] = _frameMode == "include_overlap",
                ["seam_smooth_strength"] = _enableTemporalBlend ? _temporalStrength : 0.0,
                ["seam_smooth_frames"] = Math.Max(2, _transitionFrames / 2)
            });

            currentVideo = [crossfadeNode, 0];
            
            if (_frameMode == "include_overlap")
            {
                totalFrames = totalFrames + nextFrames;
            }
            else
            {
                totalFrames = totalFrames + nextFrames - _overlapFrames;
            }
        }

        return currentVideo;
    }

    internal JArray ConcatenateAudioChunks(List<JArray> chunks, int fps)
    {
        if (chunks.Count == 0)
        {
            return null;
        }
        
        if (chunks.Count == 1)
        {
            return chunks[0];
        }

        // include_overlap keeps every video frame, so the audio must keep every sample too: a crossfade would shorten it.
        if (_frameMode == "include_overlap")
        {
            JArray currentAudio = chunks[0];
            for (int i = 1; i < chunks.Count; i++)
            {
                string concatNode = _generator.CreateNode("AudioConcat", new JObject()
                {
                    ["audio1"] = currentAudio,
                    ["audio2"] = chunks[i],
                    ["direction"] = "after"
                });
                currentAudio = new JArray(concatNode, 0);
            }
            return currentAudio;
        }

        int safeFps = fps > 0 ? fps : 24;
        JArray result = chunks[0];
        // Each section's audio also covers the overlap frames that the video join drops, so the audio must lose exactly
        // that duration too (trim + crossfade), or it drifts out of sync by a few frames per seam.
        double overlapSeconds = _overlapFrames / (double)safeFps;
        // With the crossfade off the sections still lose the overlap, joined by a hard cut (a single-sample crossfade has no audible fade).
        double crossfadeSeconds = _enableAudioCrossfade ? Math.Min(_audioCrossfadeFrames, _overlapFrames) / (double)safeFps : 0;
        for (int i = 1; i < chunks.Count; i++)
        {
            string crossfadeNode = _generator.CreateNode("AudioCrossFade", new JObject()
            {
                ["audio_a"] = result,
                ["audio_b"] = chunks[i],
                ["crossfade_samples"] = _enableAudioCrossfade ? 882 : 1,
                ["crossfade_seconds"] = crossfadeSeconds,
                ["trim_b_seconds"] = overlapSeconds - crossfadeSeconds
            });
            result = new JArray(crossfadeNode, 0);
        }
        
        return result;
    }

    /// <summary>Returns true when core's Image To Video code conditions this model on an end frame.</summary>
    public static bool SupportsEndImage(T2IModel model) =>
        VideoModelCapabilities.SupportsEndImage(model);

    /// <summary>True if the model can use 'H3 Guide Frames'.</summary>
    public static bool UsesH3Guide(T2IModel model) =>
        VideoModelCapabilities.UsesH3Guide(model);

    /// <summary>Rounds down to a length MiniMaxH3AddGuide accepts as a clip (17k + 5), or 0 for no clip.</summary>
    public static int SnapH3GuideFrames(int frames) =>
        VideoModelCapabilities.SnapH3GuideFrames(frames);

    /// <summary>True if core's CreateImageToVideo feeds all BatchLen frames as the start (Wan), instead of only the first one.</summary>
    public static bool UsesMultiFrameStart(T2IModel model) =>
        VideoModelCapabilities.UsesMultiFrameStart(model);

    /// <summary>Adjusts transition frames to match model-specific alignment constraints (4n+1 for Wan 2.1/2.2).</summary>
    public static int GetValidTransitionFrames(int frames, string compatClass) =>
        VideoModelCapabilities.GetValidTransitionFrames(frames, compatClass);

    private int GetValidTransitionFrames(int frames, T2IModel model)
    {
        string compatClass = model?.ModelClass?.CompatClass?.ID ?? "";
        int validFrames = GetValidTransitionFrames(frames, compatClass);
        if (validFrames != frames)
        {
            Logs.Debug($"[VideoConcat] Adjusted transition frames from {frames} to {validFrames} for Wan model (requires 4n+1 format)");
        }
        return validFrames;
    }
}