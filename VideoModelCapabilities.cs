using SwarmUI.Text2Image;
using SwarmUI.Utils;

namespace VideoConcat;

/// <summary>Model capability checks, frame alignment helpers, and continuation model resolution.</summary>
public static class VideoModelCapabilities
{
    /// <summary>Returns true when a Text2Video base model natively supports Image2Video continuation without requiring a separate Extension Model.</summary>
    public static bool SupportsDirectI2VContinuation(T2IModel model)
    {
        if (model?.ModelClass?.CompatClass?.IsImage2Video != true)
        {
            return false;
        }
        string compatId = model.ModelClass.CompatClass.ID ?? "";
        if (compatId == T2IModelClassSorter.CompatLtxv.ID
            || compatId == T2IModelClassSorter.CompatLtxv2.ID
            || compatId == T2IModelClassSorter.CompatMiniMaxH3.ID
            || compatId == T2IModelClassSorter.CompatHunyuanVideo1_5.ID
            || compatId == T2IModelClassSorter.CompatWan22_5b.ID)
        {
            return true;
        }
        string classId = model.ModelClass.ID ?? "";
        return classId == "hunyuan-video-i2v"
            || classId == "wan-2_1-image2video-1_3b"
            || classId == "wan-2_1-image2video-14b"
            || classId == "wan-2_1-flf2v-14b"
            || classId == "wan-2_1-vace-14b"
            || classId == "wan-2_1-vace-1_3b"
            || classId == "wan-2_2-image2video-14b"
            || classId.EndsWith("-video2world");
    }

    /// <summary>Resolves the Image2Video model used for continuation sections and whether the initial generation is Text2Video.</summary>
    public static VideoConcatenator.ContinuationModelInfo ResolveContinuationModel(T2IParamInput userInput, T2IRegisteredParam<T2IModel> extensionModelParam)
    {
        T2IModel mainModel = userInput.Get(T2IParamTypes.Model, null);
        T2IModel videoModel = userInput.Get(T2IParamTypes.VideoModel, null);
        T2IModel extensionModel = extensionModelParam is not null ? userInput.Get(extensionModelParam, null) : null;

        bool isText2Video = videoModel == null
            && mainModel != null
            && mainModel.ModelClass?.CompatClass?.IsText2Video == true;

        T2IModel continuationModel = extensionModel ?? videoModel;
        if (continuationModel == null && isText2Video && SupportsDirectI2VContinuation(mainModel))
        {
            continuationModel = mainModel;
        }

        if (continuationModel == null)
        {
            if (isText2Video)
            {
                throw new SwarmUserErrorException(
                    "Video Concatenation with Text2Video models requires an 'Extension Model' " +
                    "(any video model that supports Image2Video: LTXV, Wan I2V, SVD, Hunyuan I2V, Cosmos I2V, etc.).\n" +
                    "Please select an Extension Model in the Video Concatenation group."
                );
            }
            else
            {
                throw new SwarmUserErrorException(
                    "Video concatenation requires a Video Model selected in 'Image To Video', " +
                    "or an 'Extension Model' in the Video Concatenation group."
                );
            }
        }

        return new VideoConcatenator.ContinuationModelInfo(continuationModel, isText2Video);
    }

    /// <summary>Returns true when core's Image To Video code conditions this model on an end frame.</summary>
    public static bool SupportsEndImage(T2IModel model)
    {
        string compatClass = model?.ModelClass?.CompatClass?.ID ?? "";
        return compatClass == T2IModelClassSorter.CompatLtxv.ID || compatClass == T2IModelClassSorter.CompatLtxv2.ID || compatClass == T2IModelClassSorter.CompatMiniMaxH3.ID
            || compatClass == "wan-21-14b" || compatClass == "wan-21-1_3b" || model?.ModelClass?.ID == "wan-2_2-image2video-14b";
    }

    /// <summary>True if the model can use 'H3 Guide Frames'.</summary>
    public static bool UsesH3Guide(T2IModel model)
    {
        return model?.ModelClass?.CompatClass?.ID == T2IModelClassSorter.CompatMiniMaxH3.ID;
    }

    /// <summary>Rounds down to a length MiniMaxH3AddGuide accepts as a clip (17k + 5), or 0 for no clip.</summary>
    public static int SnapH3GuideFrames(int frames)
    {
        return frames < 5 ? 0 : frames - (frames - 5) % 17;
    }

    /// <summary>True if core's CreateImageToVideo feeds all BatchLen frames as the start (Wan), instead of only the first one.</summary>
    public static bool UsesMultiFrameStart(T2IModel model)
    {
        string compatClass = model?.ModelClass?.CompatClass?.ID ?? "";
        return compatClass == "wan-21-14b" || compatClass == "wan-21-1_3b" || compatClass == "wan-22-5b";
    }

    /// <summary>Adjusts transition frames to match model-specific alignment constraints (4n+1 for Wan 2.1/2.2).</summary>
    public static int GetValidTransitionFrames(int frames, string compatClass)
    {
        if (!string.IsNullOrEmpty(compatClass) && (compatClass.StartsWith("wan-21") || compatClass.StartsWith("wan-22")))
        {
            int remainder = (frames - 1) % 4;
            if (remainder == 0 && frames >= 5)
            {
                return frames;
            }
            int lower = frames - remainder;
            int upper = lower + 4;
            int validFrames = (frames - lower) < (upper - frames) ? lower : upper;
            return Math.Max(5, validFrames);
        }

        return frames;
    }
}
