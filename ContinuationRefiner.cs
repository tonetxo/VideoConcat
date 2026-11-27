using FreneticUtilities.FreneticExtensions;
using Newtonsoft.Json.Linq;
using SwarmUI.Builtin_ComfyUIBackend;
using SwarmUI.Text2Image;
using SwarmUI.Utils;

namespace VideoConcat;

/// <summary>Resolves and applies Refiner latent-model upscaling on continuation sections, mirroring the core Refiner pass.</summary>
internal sealed class ContinuationRefiner
{
    private readonly WorkflowGenerator _generator;
    private readonly Func<Image, JArray> _loadFinalEndImage;
    private readonly Func<JArray, JToken, JToken, JArray, Image, JArray> _addH3Guides;

    public ContinuationRefiner(
        WorkflowGenerator generator,
        Func<Image, JArray> loadFinalEndImage,
        Func<JArray, JToken, JToken, JArray, Image, JArray> addH3Guides)
    {
        _generator = generator;
        _loadFinalEndImage = loadFinalEndImage;
        _addH3Guides = addH3Guides;
    }

    /// <summary>Returns the Refiner latent-model upscale settings to mirror on continuations, or null when the first section was not refined that way.</summary>
    public VideoConcatenator.ContinuationRefineInfo Resolve(T2IModel continuationModel, bool isText2Video)
    {
        T2IParamInput input = _generator.UserInput;
        // In Image2Video mode the refiner runs on the init image, not on the video, so the first section is not upscaled.
        if (!isText2Video || !input.TryGet(T2IParamTypes.RefinerMethod, out string method) || !input.TryGet(T2IParamTypes.RefinerControl, out double refinerControl))
        {
            return null;
        }
        if (!input.TryGet(T2IParamTypes.RefinerUpscale, out double refineUpscale) || refineUpscale == 1)
        {
            return null;
        }
        string upscaleMethod = input.Get(ComfyUIBackendExtension.RefinerUpscaleMethod, "None");
        if (!upscaleMethod.StartsWith("latentmodel-"))
        {
            return null;
        }
        string compatId = continuationModel?.ModelClass?.CompatClass?.ID ?? "";
        if (compatId != T2IModelClassSorter.CompatMiniMaxH3.ID && compatId != T2IModelClassSorter.CompatLtxv2.ID && compatId != T2IModelClassSorter.CompatHunyuanVideo1_5.ID)
        {
            Logs.Warning($"[VideoConcat] Refiner latent-model upscale is not supported on continuations for '{compatId}', continuations run at the upscaled resolution");
            return null;
        }
        T2IModel mainModel = input.Get(T2IParamTypes.Model, null);
        if (mainModel?.ModelClass?.CompatClass?.ID != compatId)
        {
            Logs.Warning($"[VideoConcat] Extension Model class '{compatId}' differs from the main model, the Refiner latent upscale model cannot be reused, continuations run at the upscaled resolution");
            return null;
        }
        int baseWidth = input.GetImageWidth();
        int baseHeight = input.GetImageHeight();
        // Same target size as the core Refiner step.
        int width = ((int)Math.Round(baseWidth * refineUpscale) / 16) * 16;
        int height = ((int)Math.Round(baseHeight * refineUpscale) / 16) * 16;
        if (compatId == T2IModelClassSorter.CompatMiniMaxH3.ID)
        {
            width = (width / 32) * 32;
            height = (height / 32) * 32;
        }
        int steps = input.Get(T2IParamTypes.RefinerSteps, input.Get(T2IParamTypes.Steps, 20, sectionId: T2IParamInput.SectionID_Refiner), sectionId: T2IParamInput.SectionID_Refiner);
        int startStep = refinerControl <= 0 ? steps : (int)Math.Round(steps * (1 - refinerControl));
        double cfg = input.Get(T2IParamTypes.RefinerCFGScale, input.Get(T2IParamTypes.CFGScale, 7, sectionId: T2IParamInput.SectionID_Refiner), sectionId: T2IParamInput.SectionID_Refiner);
        return new VideoConcatenator.ContinuationRefineInfo(upscaleMethod.After("latentmodel-"), baseWidth, baseHeight, width, height, steps, startStep, cfg, method != "StepSwapNoisy");
    }

    /// <summary>Latent-upscales a base-resolution continuation section and refines it, like the core Refiner step does for the first section.</summary>
    public WGNodeData Apply(
        WorkflowGenerator.ImageToVideoGenInfo genInfo,
        WGNodeData decoded,
        JArray sourceFrames,
        VideoConcatenator.ContinuationRefineInfo refine,
        long seed,
        int sectionIndex,
        JArray h3BaseCond)
    {
        WGNodeData vae = genInfo.Vae;
        WGNodeData audioVae = _generator.CurrentAudioVae;
        string compatId = genInfo.VideoModel?.ModelClass?.CompatClass?.ID ?? "";
        // The decoded section comes straight from a VAE decode, so this resolves back to the sampled latent (no re-encode).
        WGNodeData latent = decoded.EncodeToLatent(vae);
        JArray pos = genInfo.PosCond, neg = genInfo.NegCond;
        // Previous section's frame at full resolution, to re-anchor the refine pass.
        string firstFrameNode = _generator.CreateNode("ImageFromBatch", new JObject()
        {
            ["image"] = sourceFrames,
            ["batch_index"] = 0,
            ["length"] = 1
        });
        JArray firstFrame = [firstFrameNode, 0];
        string upscaleHelperKey = $"videoconcat_latentupscale_{refine.UpscaleModel}";
        string upscaleLoader;
        if (_generator.NodeHelpers.TryGetValue(upscaleHelperKey, out string cachedUpscaleId))
        {
            upscaleLoader = cachedUpscaleId;
        }
        else if (_generator.Workflow.TryGetValue("27", out JToken node27Token)
            && node27Token is JObject node27
            && $"{node27["class_type"]}" == "LatentUpscaleModelLoader"
            && $"{node27["inputs"]?["model_name"]}" == refine.UpscaleModel)
        {
            upscaleLoader = "27";
            _generator.NodeHelpers[upscaleHelperKey] = upscaleLoader;
        }
        else
        {
            upscaleLoader = _generator.CreateNode("LatentUpscaleModelLoader", new JObject()
            {
                ["model_name"] = refine.UpscaleModel
            });
            _generator.NodeHelpers[upscaleHelperKey] = upscaleLoader;
        }
        JArray upscaleModel = [upscaleLoader, 0];
        if (compatId == T2IModelClassSorter.CompatMiniMaxH3.ID)
        {
            // Rejoin the section's audio first, like the core Refiner (the upscale node passes audio through unchanged).
            latent = latent.AsSamplingLatent(vae, audioVae);
            string upscaled = _generator.CreateNode("MiniMaxH3LatentUpscaleWithModel", new JObject()
            {
                ["model"] = upscaleModel,
                ["samples"] = latent.Path,
                ["width"] = refine.Width,
                ["height"] = refine.Height
            });
            latent = latent.WithPath([upscaled, 0]);
            if (h3BaseCond is not null)
            {
                // Guides were encoded at the base resolution too, so they restart from the conditioning without keyframes.
                pos = _addH3Guides(h3BaseCond, vae.Path, latent.Path, sourceFrames, genInfo.VideoEndImage);
            }
            else
            {
                // The section's keyframe latent was encoded at the base resolution, replace it with one matching the upscaled latent.
                JObject keyframeInputs = new()
                {
                    ["vae"] = vae.Path,
                    ["latent"] = latent.Path,
                    ["conditioning"] = pos,
                    ["first_frame"] = firstFrame
                };
                // This node replaces the section's keyframes, so the end frame has to be passed again.
                if (genInfo.VideoEndImage is not null)
                {
                    keyframeInputs["last_frame"] = _loadFinalEndImage(genInfo.VideoEndImage);
                }
                string keyframes = _generator.CreateNode("SwarmMiniMaxH3AddKeyframes", keyframeInputs);
                pos = [keyframes, 0];
            }
        }
        else if (compatId == T2IModelClassSorter.CompatLtxv2.ID)
        {
            latent = latent.AsLatentImage(vae);
            string cropGuides = _generator.CreateNode("LTXVCropGuides", new JObject()
            {
                ["positive"] = pos,
                ["negative"] = neg,
                ["latent"] = latent.Path
            });
            pos = [cropGuides, 0];
            neg = [cropGuides, 1];
            string upscaled = _generator.CreateNode("LTXVLatentUpsampler", new JObject()
            {
                ["vae"] = vae.Path,
                ["samples"] = new JArray(cropGuides, 2),
                ["upscale_model"] = upscaleModel
            });
            string preproc = _generator.CreateNode("LTXVPreprocess", new JObject()
            {
                ["image"] = firstFrame,
                ["img_compression"] = 18
            });
            string anchored = _generator.CreateNode("LTXVImgToVideoInplace", new JObject()
            {
                ["vae"] = vae.Path,
                ["image"] = new JArray(preproc, 0),
                ["latent"] = new JArray(upscaled, 0),
                ["strength"] = 1.0,
                ["bypass"] = false
            });
            latent = latent.WithPath([anchored, 0], WGNodeData.DT_LATENT_VIDEO);
            // LTXVCropGuides dropped the end frame guide of the first pass, so the refine pass needs its own.
            if (genInfo.VideoEndImage is not null && refine.StartStep < refine.Steps)
            {
                string endGuide = _generator.CreateNode("LTXVAddGuide", new JObject()
                {
                    ["positive"] = pos,
                    ["negative"] = neg,
                    ["vae"] = vae.Path,
                    ["latent"] = latent.Path,
                    ["image"] = _loadFinalEndImage(genInfo.VideoEndImage),
                    ["frame_idx"] = -1,
                    ["strength"] = 1
                });
                pos = [endGuide, 0];
                neg = [endGuide, 1];
                latent = latent.WithPath([endGuide, 2], WGNodeData.DT_LATENT_VIDEO);
            }
        }
        else
        {
            latent = latent.AsLatentImage(vae);
            string upscaled = _generator.CreateNode("HunyuanVideo15LatentUpscaleWithModel", new JObject()
            {
                ["model"] = upscaleModel,
                ["samples"] = latent.Path,
                ["upscale_method"] = "bilinear",
                ["width"] = refine.Width,
                ["height"] = refine.Height,
                ["crop"] = "disabled"
            });
            latent = latent.WithPath([upscaled, 0], WGNodeData.DT_LATENT_VIDEO);
            // The I2V conditioning carries the start image latent at the base resolution, rebuild it at the upscaled one.
            if (_generator.Workflow[$"{pos[0]}"] is JObject i2vNode && $"{i2vNode["class_type"]}" == "HunyuanVideo15ImageToVideo")
            {
                JObject i2vInputs = (JObject)i2vNode["inputs"].DeepClone();
                i2vInputs["width"] = refine.Width;
                i2vInputs["height"] = refine.Height;
                i2vInputs["start_image"] = firstFrame;
                string rebuilt = _generator.CreateNode("HunyuanVideo15ImageToVideo", i2vInputs);
                pos = [rebuilt, 0];
                neg = [rebuilt, 1];
            }
            else
            {
                Logs.Warning($"[VideoConcat] Section {sectionIndex}: HunyuanVideo15ImageToVideo conditioning not found, refining with the base resolution conditioning");
            }
        }
        latent.Width = refine.Width;
        latent.Height = refine.Height;
        if (refine.StartStep < refine.Steps)
        {
            latent = latent.AsSamplingLatent(vae, audioVae);
            string explicitSampler = _generator.UserInput.Get(ComfyUIBackendExtension.SamplerParam, null, sectionId: T2IParamInput.SectionID_Refiner, includeBase: false) ?? _generator.UserInput.Get(ComfyUIBackendExtension.RefinerSamplerParam, null);
            string explicitScheduler = _generator.UserInput.Get(ComfyUIBackendExtension.SchedulerParam, null, sectionId: T2IParamInput.SectionID_Refiner, includeBase: false) ?? _generator.UserInput.Get(ComfyUIBackendExtension.RefinerSchedulerParam, null);
            string sampled = _generator.CreateKSampler(genInfo.Model.Path, pos, neg, latent.Path, refine.Cfg, refine.Steps, refine.StartStep, 10000,
                seed, false, refine.AddNoise, doTiled: _generator.UserInput.Get(T2IParamTypes.RefinerDoTiling, false),
                explicitSampler: explicitSampler, explicitScheduler: explicitScheduler, sectionId: T2IParamInput.SectionID_Refiner);
            latent = latent.WithPath([sampled, 0]);
        }
        WGNodeData result = latent.AsRawImage(vae);
        result.Width = refine.Width;
        result.Height = refine.Height;
        Logs.Debug($"[VideoConcat] Section {sectionIndex}: latent upscaled to {refine.Width}x{refine.Height} and refined ({refine.Steps - refine.StartStep} steps)");
        return result;
    }
}
