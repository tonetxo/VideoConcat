"""
Video Concatenation nodes for SwarmUI extension.
"""

import logging
import torch
import numpy as np
import os
import io
import random
import struct
import subprocess
import time
import wave
from PIL import Image


__version__ = "2.6.0"

logger = logging.getLogger("VideoConcat")


def _get_ffmpeg_path():
    """Get ffmpeg path: prefer imageio_ffmpeg bundled binary, fallback to system ffmpeg."""
    try:
        from imageio_ffmpeg import get_ffmpeg_exe

        ffmpeg_path = get_ffmpeg_exe()
        if os.path.isfile(ffmpeg_path):
            return ffmpeg_path
    except Exception as e:
        logger.debug("imageio_ffmpeg unavailable, falling back to system ffmpeg: %s", e)
    return "ffmpeg"


_nvenc_available = None
_nvenc_ffmpeg_exe = None


def _check_nvenc_available(ffmpeg_path=None):
    """Check if NVENC encoding is available in any detected ffmpeg binary. Result is cached."""
    global _nvenc_available, _nvenc_ffmpeg_exe
    if _nvenc_available is not None:
        return _nvenc_available
    candidates = []
    for path in [ffmpeg_path or _get_ffmpeg_path(), "ffmpeg"]:
        if path and path not in candidates:
            candidates.append(path)
    for path in candidates:
        try:
            result = subprocess.run(
                [path, "-encoders"], capture_output=True, text=True, timeout=10
            )
            if "h264_nvenc" in result.stdout:
                _nvenc_available = True
                _nvenc_ffmpeg_exe = path
                return True
        except Exception as e:
            logger.debug("NVENC probe failed for '%s': %s", path, e)
            continue
    _nvenc_available = False
    _nvenc_ffmpeg_exe = None
    return False


def _resolve_ffmpeg_exe(format_name, ffmpeg_path=None):
    """Return (ffmpeg_exe, use_nvenc) appropriate for the requested output format."""
    base_ffmpeg = ffmpeg_path or _get_ffmpeg_path()
    if format_name == "webm":
        return base_ffmpeg, False
    use_nvenc = _check_nvenc_available(base_ffmpeg)
    if use_nvenc and _nvenc_ffmpeg_exe:
        return _nvenc_ffmpeg_exe, True
    return base_ffmpeg, use_nvenc


class VideoColorMatch:
    """
    Matches the per-channel mean and standard deviation of a video to a reference video.
    Supports 'decay' (fades linearly over 'blend_frames'), 'constant' (one correction measured
    on 'source_frames' applied across the full video), and 'fade_out' (linearly fades to 0
    by the last frame).
    """

    @classmethod
    def INPUT_TYPES(s):
        return {
            "required": {
                "video": ("IMAGE",),
                "reference": ("IMAGE",),
                "strength": (
                    "FLOAT",
                    {
                        "default": 0.5,
                        "min": 0.0,
                        "max": 1.0,
                        "step": 0.05,
                        "tooltip": "Max strength at the start of the video. Decays linearly to 0 over 'blend_frames'.",
                    },
                ),
                "blend_frames": (
                    "INT",
                    {
                        "default": 0,
                        "min": 0,
                        "max": 500,
                        "step": 1,
                        "tooltip": "How many frames to apply color matching with linear decay. 0 = apply to all frames at full strength.",
                    },
                ),
            },
            "optional": {
                "mode": (
                    ["decay", "constant", "fade_out"],
                    {
                        "default": "decay",
                        "tooltip": "decay: per-frame match fading out over 'blend_frames'. constant: one correction, measured on the first 'source_frames' of the video against the reference, applied to every frame. fade_out: same correction as constant, fading linearly to none on the last frame.",
                    },
                ),
                "source_frames": (
                    "INT",
                    {
                        "default": 1,
                        "min": 1,
                        "max": 500,
                        "tooltip": "constant mode: leading frames of 'video' that show the same content as 'reference'.",
                    },
                ),
            },
        }

    RETURN_TYPES = ("IMAGE",)
    FUNCTION = "match_colors"
    CATEGORY = "SwarmUI/video"
    DESCRIPTION = "Match colors between video sections for visual coherence."

    def match_colors(self, video, reference, strength, blend_frames=0, mode="decay", source_frames=1):
        if strength <= 0 or video.shape[0] == 0 or reference.shape[0] == 0:
            return (video,)

        if reference.device != video.device or reference.dtype != video.dtype:
            reference = reference.to(device=video.device, dtype=video.dtype)

        ref_flat = reference.reshape(-1, reference.shape[-1])
        ref_var, ref_mean = torch.var_mean(ref_flat, dim=0, correction=0)
        ref_std = ref_var.sqrt().clamp_(min=0.01).reshape(1, 1, 1, -1)
        ref_mean = ref_mean.reshape(1, 1, 1, -1)

        if mode in ("constant", "fade_out"):
            src = video[: max(1, min(source_frames, video.shape[0]))]
            src_flat = src.reshape(-1, src.shape[-1])
            src_var, src_mean = torch.var_mean(src_flat, dim=0, correction=0)
            src_std = src_var.sqrt().clamp_(min=0.01).reshape(1, 1, 1, -1)
            src_mean = src_mean.reshape(1, 1, 1, -1)

            r = ref_std / src_std
            shift = ref_mean - src_mean * r
            if mode == "fade_out":
                if video.shape[0] == 1:
                    weight = video.new_zeros((1, 1, 1, 1))
                else:
                    weight = torch.linspace(
                        strength, 0.0, video.shape[0], device=video.device, dtype=video.dtype
                    ).view(-1, 1, 1, 1)
            else:
                weight = strength
            eff_scale = 1.0 + weight * (r - 1.0)
            eff_shift = weight * shift
            return (torch.addcmul(eff_shift, video, eff_scale).clamp_(0.0, 1.0),)

        vid_var, vid_mean = torch.var_mean(video, dim=(1, 2), keepdim=True, correction=0)
        vid_std = vid_var.sqrt().clamp_(min=0.01)

        r = ref_std / vid_std
        shift = ref_mean - vid_mean * r

        if blend_frames > 0 and blend_frames < video.shape[0]:
            weight = torch.zeros((video.shape[0], 1, 1, 1), device=video.device, dtype=video.dtype)
            weight[:blend_frames, 0, 0, 0] = torch.linspace(
                strength, 0.0, blend_frames, device=video.device, dtype=video.dtype
            )
        else:
            weight = strength

        eff_scale = 1.0 + weight * (r - 1.0)
        eff_shift = weight * shift
        return (torch.addcmul(eff_shift, video, eff_scale).clamp_(0.0, 1.0),)


class VideoTemporalBlend:
    """
    Applies temporal smoothing/blending to reduce flickering between frames.
    """

    @classmethod
    def INPUT_TYPES(s):
        return {
            "required": {
                "video": ("IMAGE",),
                "blend_strength": (
                    "FLOAT",
                    {
                        "default": 0.5,
                        "min": 0.0,
                        "max": 1.0,
                        "step": 0.05,
                        "tooltip": "Strength of temporal blending. Higher = more smoothing.",
                    },
                ),
                "blend_frames": (
                    "INT",
                    {
                        "default": 12,
                        "min": 1,
                        "max": 60,
                        "tooltip": "Number of frames affected by blending.",
                    },
                ),
                "mode": (
                    ["transition_only", "full_video"],
                    {
                        "default": "transition_only",
                        "tooltip": "transition_only: blend only near transitions. full_video: blend entire video.",
                    },
                ),
            }
        }

    RETURN_TYPES = ("IMAGE",)
    FUNCTION = "temporal_blend"
    CATEGORY = "SwarmUI/video"
    DESCRIPTION = "Apply temporal blending to reduce flickering."

    def temporal_blend(
        self, video, blend_strength, blend_frames, mode="transition_only"
    ):
        if blend_strength <= 0:
            return (video,)

        frames = video.shape[0]
        result = video.clone()

        if mode == "transition_only":
            n = min(blend_frames, frames)
            if n > 1:
                indices = torch.arange(1, n, device=video.device, dtype=video.dtype)
                factors = blend_strength * (1.0 - indices / blend_frames) * 0.5
                weight = factors.view(-1, 1, 1, 1)
                result[1:n] = result[1:n] * (1 - weight) + result[:n-1] * weight

            start = max(1, frames - blend_frames)
            if start < frames - 1:
                indices = torch.arange(start, frames - 1, device=video.device, dtype=video.dtype)
                factors = blend_strength * (indices - (frames - blend_frames)) / blend_frames * 0.5
                weight = factors.view(-1, 1, 1, 1)
                result[start:frames-1] = result[start:frames-1] * (1 - weight) + result[start+1:frames] * weight
        else:
            factor = blend_strength * min(1.0, blend_frames / max(1, frames)) * 0.5
            result[1:] = result[1:] * (1 - factor) + result[:-1] * factor

        return (result,)


class VideoCrossFadeTransition:
    """
    Creates a crossfade transition between two video sections.
    """

    @classmethod
    def INPUT_TYPES(s):
        return {
            "required": {
                "video_a": ("IMAGE",),
                "video_b": ("IMAGE",),
                "transition_frames": (
                    "INT",
                    {
                        "default": 12,
                        "min": 1,
                        "max": 60,
                        "tooltip": "Number of frames for the crossfade transition.",
                    },
                ),
                "blend_mode": (
                    ["crossfade", "fade_to_black", "fade_to_white", "dissolve"],
                    {"default": "crossfade"},
                ),
                "include_overlap": (
                    "BOOLEAN",
                    {
                        "default": False,
                        "tooltip": "If True, include overlap frames in output (longer video). If False, exclude overlap (same length as combined).",
                    },
                ),
            },
            "optional": {
                "seam_smooth_strength": (
                    "FLOAT",
                    {
                        "default": 0.0,
                        "min": 0.0,
                        "max": 1.0,
                        "step": 0.05,
                        "tooltip": "Temporal smoothing around the point where video_b's new content starts. 0 = off.",
                    },
                ),
                "seam_smooth_frames": (
                    "INT",
                    {
                        "default": 4,
                        "min": 1,
                        "max": 30,
                        "tooltip": "Frames on each side of the seam affected by the smoothing (linear falloff).",
                    },
                ),
            },
        }

    RETURN_TYPES = ("IMAGE",)
    FUNCTION = "crossfade"
    CATEGORY = "SwarmUI/video"
    DESCRIPTION = "Create a crossfade transition between two video sections."

    def crossfade(
        self, video_a, video_b, transition_frames, blend_mode, include_overlap=False,
        seam_smooth_strength=0.0, seam_smooth_frames=4,
    ):
        frames_a = video_a.shape[0]
        frames_b = video_b.shape[0]
        if frames_a == 0:
            return (video_b,)
        if frames_b == 0:
            return (video_a,)

        if video_a.shape[1:] != video_b.shape[1:]:
            raise ValueError(
                f"VideoCrossFadeTransition shape mismatch: video_a={tuple(video_a.shape[1:])}, video_b={tuple(video_b.shape[1:])}"
            )

        if video_b.device != video_a.device or video_b.dtype != video_a.dtype:
            video_b = video_b.to(device=video_a.device, dtype=video_a.dtype)

        trans = max(0, min(transition_frames, frames_a, frames_b))
        h, w, c = video_a.shape[1], video_a.shape[2], video_a.shape[3]

        if trans == 0:
            result = torch.cat([video_a, video_b], dim=0)
            if seam_smooth_strength > 0:
                result = self._smooth_seam(result, frames_a, seam_smooth_strength, seam_smooth_frames)
            return (result,)

        output_frames = (frames_a + frames_b) if include_overlap else (frames_a + frames_b - trans)
        result = torch.empty((output_frames, h, w, c), dtype=video_a.dtype, device=video_a.device)

        if include_overlap:
            result[:frames_a] = video_a
            result[frames_a:] = video_b
            trans_start = frames_a - trans
        else:
            trans_start = frames_a - trans
            if trans_start > 0:
                result[:trans_start] = video_a[:trans_start]
            if frames_b > trans:
                result[trans_start + trans :] = video_b[trans:]

        va = video_a[frames_a - trans : frames_a]
        vb = video_b[:trans]
        out_slice = result[trans_start : trans_start + trans]
        t_flat = torch.arange(trans, device=video_a.device, dtype=video_a.dtype) / trans

        if blend_mode == "crossfade":
            t = t_flat.view(trans, 1, 1, 1)
            out_slice.copy_(va).lerp_(vb, t)
        elif blend_mode == "fade_to_black":
            first_half = t_flat < 0.5
            second_half = ~first_half
            if first_half.any():
                w_a = (1.0 - t_flat[first_half] * 2.0).view(-1, 1, 1, 1)
                out_slice[first_half] = va[first_half] * w_a
            if second_half.any():
                w_b = ((t_flat[second_half] - 0.5) * 2.0).view(-1, 1, 1, 1)
                out_slice[second_half] = vb[second_half] * w_b
        elif blend_mode == "fade_to_white":
            first_half = t_flat < 0.5
            second_half = ~first_half
            if first_half.any():
                alpha = (t_flat[first_half] * 2.0).view(-1, 1, 1, 1)
                out_slice[first_half] = va[first_half] * (1.0 - alpha) + alpha
            if second_half.any():
                beta = ((t_flat[second_half] - 0.5) * 2.0).view(-1, 1, 1, 1)
                out_slice[second_half] = (1.0 - beta) + vb[second_half] * beta
        elif blend_mode == "dissolve":
            t = t_flat.view(trans, 1, 1, 1)
            mask = torch.rand((trans, h, w, c), device=video_a.device, dtype=video_a.dtype) < t
            torch.where(mask, vb, va, out=out_slice)
        else:
            out_slice.copy_(va)

        if seam_smooth_strength > 0:
            result = self._smooth_seam(result, frames_a, seam_smooth_strength, seam_smooth_frames)

        return (result,)

    @staticmethod
    def _smooth_seam(video, seam, strength, radius):
        """Blend each frame near 'seam' with its neighbours, strongest at the seam and fading out over 'radius' frames."""
        frames = video.shape[0]
        lo = max(1, seam - radius)
        hi = min(frames - 1, seam + radius)
        if lo >= hi:
            return video
        window = video[lo - 1 : hi + 1].clone()
        count = hi - lo
        idx = torch.arange(lo, hi, device=video.device, dtype=video.dtype)
        dist = (idx + 0.5 - seam).abs()
        w = (strength * 0.5 * (1.0 - dist / (radius + 0.5)).clamp_(min=0.0)).view(-1, 1, 1, 1)
        nbr_avg = (window[0:count] + window[2 : count + 2]) * 0.5
        video[lo:hi] = window[1 : count + 1] * (1.0 - w) + nbr_avg * w
        return video


class VideoBatch:
    """
    Combines multiple video frames into a single batch.
    """

    @classmethod
    def INPUT_TYPES(s):
        return {
            "required": {
                "video": ("IMAGE",),
            }
        }

    RETURN_TYPES = ("IMAGE",)
    FUNCTION = "batch"
    CATEGORY = "SwarmUI/video"
    DESCRIPTION = "Batch video frames together."

    def batch(self, video):
        return (video,)


class EmptyLatentVideo:
    """
    Creates an empty latent for video generation.
    """

    @classmethod
    def INPUT_TYPES(s):
        return {
            "required": {
                "width": (
                    "INT",
                    {
                        "default": 512,
                        "min": 64,
                        "max": 2048,
                        "tooltip": "Width of the video.",
                    },
                ),
                "height": (
                    "INT",
                    {
                        "default": 512,
                        "min": 64,
                        "max": 2048,
                        "tooltip": "Height of the video.",
                    },
                ),
                "length": (
                    "INT",
                    {
                        "default": 25,
                        "min": 1,
                        "max": 1000,
                        "tooltip": "Number of frames.",
                    },
                ),
                "batch_size": ("INT", {"default": 1, "min": 1, "max": 100}),
            }
        }

    RETURN_TYPES = ("LATENT",)
    FUNCTION = "generate"
    CATEGORY = "SwarmUI/latent"
    DESCRIPTION = "Create empty latent for video generation."

    def generate(self, width, height, length, batch_size):
        latent = torch.zeros([batch_size, 4, height // 8, width // 8])
        return ({"samples": latent, "length": length},)


class AudioCrossFade:
    """
    Crossfade between two audio tracks during an overlap region.
    This mirrors the video crossfade behavior for smooth audio transitions.
    """

    @classmethod
    def INPUT_TYPES(s):
        return {
            "required": {
                "audio_a": ("AUDIO",),
                "audio_b": ("AUDIO",),
                "crossfade_samples": (
                    "INT",
                    {
                        "default": 882,
                        "min": 1,
                        "max": 88200,
                        "tooltip": "Number of audio samples for crossfade (882 = ~20ms at 44.1kHz)",
                    },
                ),
            },
            "optional": {
                "crossfade_seconds": (
                    "FLOAT",
                    {
                        "default": 0.0,
                        "min": 0.0,
                        "max": 10.0,
                        "step": 0.001,
                        "tooltip": "If > 0, overrides crossfade_samples using the real sample rate.",
                    },
                ),
                "trim_b_seconds": (
                    "FLOAT",
                    {
                        "default": 0.0,
                        "min": 0.0,
                        "max": 10.0,
                        "step": 0.001,
                        "tooltip": "Seconds dropped from the start of audio_b before the crossfade (keeps sync with a video join that drops overlap frames).",
                    },
                ),
            },
        }

    RETURN_TYPES = ("AUDIO",)
    FUNCTION = "crossfade"
    CATEGORY = "SwarmUI/audio"
    DESCRIPTION = "Crossfade two audio tracks. Audio A fades out while Audio B fades in during overlap."

    def crossfade(self, audio_a, audio_b, crossfade_samples, crossfade_seconds=0.0, trim_b_seconds=0.0):
        sample_rate = (
            audio_a.get("sample_rate", 44100) if isinstance(audio_a, dict) else 44100
        )
        sample_rate_b = (
            audio_b.get("sample_rate", sample_rate) if isinstance(audio_b, dict) else sample_rate
        )
        if crossfade_seconds > 0:
            crossfade_samples = max(1, int(round(crossfade_seconds * sample_rate)))
        if crossfade_samples <= 0:
            return (audio_a,)

        waveform_a = (
            audio_a.get("waveform", audio_a) if isinstance(audio_a, dict) else audio_a
        )
        waveform_b = (
            audio_b.get("waveform", audio_b) if isinstance(audio_b, dict) else audio_b
        )

        was_3d = waveform_a.dim() == 3 or waveform_b.dim() == 3

        if waveform_a.dim() == 3:
            waveform_a = waveform_a[0]
        elif waveform_a.dim() == 1:
            waveform_a = waveform_a.unsqueeze(0)

        if waveform_b.dim() == 3:
            waveform_b = waveform_b[0]
        elif waveform_b.dim() == 1:
            waveform_b = waveform_b.unsqueeze(0)

        if waveform_b.device != waveform_a.device or waveform_b.dtype != waveform_a.dtype:
            waveform_b = waveform_b.to(device=waveform_a.device, dtype=waveform_a.dtype)

        if (
            sample_rate_b != sample_rate
            and sample_rate_b > 0
            and sample_rate > 0
            and waveform_b.shape[-1] > 0
        ):
            target_len = max(1, int(round(waveform_b.shape[-1] * sample_rate / sample_rate_b)))
            logger.info(
                "[AudioCrossFade] Resampling audio_b from %s Hz to %s Hz (%s -> %s samples)",
                sample_rate_b,
                sample_rate,
                waveform_b.shape[-1],
                target_len,
            )
            waveform_b = torch.nn.functional.interpolate(
                waveform_b.unsqueeze(0),
                size=target_len,
                mode="linear",
                align_corners=False,
            ).squeeze(0)

        if waveform_a.shape[-1] == 0:
            return (audio_b,)
        if waveform_b.shape[-1] == 0:
            return (audio_a,)

        trim = int(round(trim_b_seconds * sample_rate))
        if trim > 0 and waveform_b.shape[-1] > 1:
            trim = min(trim, waveform_b.shape[-1] - 1)
            waveform_b = waveform_b[:, trim:]

        samples_a = waveform_a.shape[-1]
        samples_b = waveform_b.shape[-1]
        crossfade = min(crossfade_samples, samples_a, samples_b)

        if crossfade <= 0:
            return (audio_a,)

        num_channels_a = waveform_a.shape[0]
        num_channels_b = waveform_b.shape[0]
        output_channels = max(num_channels_a, num_channels_b)

        if num_channels_a < output_channels:
            repeats = (output_channels + num_channels_a - 1) // num_channels_a
            waveform_a = waveform_a.repeat(repeats, 1)[:output_channels]
        if num_channels_b < output_channels:
            repeats = (output_channels + num_channels_b - 1) // num_channels_b
            waveform_b = waveform_b.repeat(repeats, 1)[:output_channels]

        non_overlap_a = samples_a - crossfade
        total_samples = samples_a + samples_b - crossfade

        result = torch.zeros(
            (output_channels, total_samples),
            dtype=waveform_a.dtype,
            device=waveform_a.device,
        )

        result[:, :non_overlap_a] = waveform_a[:, :non_overlap_a]

        fade_out = torch.linspace(
            1.0,
            0.0,
            crossfade,
            dtype=waveform_a.dtype,
            device=waveform_a.device,
        )
        fade_in = torch.linspace(
            0.0,
            1.0,
            crossfade,
            dtype=waveform_b.dtype,
            device=waveform_b.device,
        )

        result[:, non_overlap_a:samples_a] = (
            waveform_a[:, non_overlap_a:] * fade_out.unsqueeze(0)
            + waveform_b[:, :crossfade] * fade_in.unsqueeze(0)
        )

        result[:, samples_a:] = waveform_b[:, crossfade:]

        if was_3d:
            result = result.unsqueeze(0)

        if isinstance(audio_a, dict):
            return ({"waveform": result, "sample_rate": sample_rate},)
        return (result,)


class VideoFastSave:
    """
    Fast video save node using GPU-accelerated encoding (NVENC) when available.
    Falls back to CPU encoding with optimized settings if NVENC is not available.
    Uses imageio_ffmpeg bundled binary for reliability.
    """

    @classmethod
    def INPUT_TYPES(s):
        return {
            "required": {
                "images": ("IMAGE",),
                "fps": (
                    "FLOAT",
                    {"default": 24.0, "min": 0.01, "max": 120.0, "step": 0.01},
                ),
                "quality": (["fast", "balanced", "quality"], {"default": "balanced"}),
                "format": (["h264-mp4", "h265-mp4", "h264_nvenc-mp4", "h265_nvenc-mp4", "av1_nvenc-mp4", "webm"], {"default": "h264-mp4"}),
            },
            "optional": {
                "audio": ("AUDIO",),
            },
        }

    RETURN_TYPES = ("IMAGE",)
    OUTPUT_NODE = True
    FUNCTION = "save_video"
    CATEGORY = "SwarmUI/video"
    DESCRIPTION = "Fast video save with GPU acceleration (NVENC) support."

    @staticmethod
    def _nvenc_video_args(codec, settings):
        """Return common NVENC MP4 encoding arguments with BT.709 color metadata and faststart."""
        return [
            "-c:v", codec,
            "-preset", settings["nvenc_preset"],
            "-cq", settings["nvenc_cq"],
            "-pix_fmt", "yuv420p",
            "-color_range", "pc",
            "-colorspace", "bt709",
            "-color_primaries", "bt709",
            "-color_trc", "bt709",
            "-movflags", "+faststart",
        ]

    @staticmethod
    def _build_encode_profile(format_name, settings, use_nvenc):
        """Return (video_args, ext, type_num, audio_args) for the requested format."""
        aac_audio = ["-c:a", "aac", "-b:a", "192k"]
        if format_name == "h264-mp4":
            if use_nvenc:
                video_args = VideoFastSave._nvenc_video_args("h264_nvenc", settings)
            else:
                video_args = [
                    "-c:v", "libx264",
                    "-preset", settings["cpu_preset"],
                    "-crf", settings["cpu_crf"],
                    "-pix_fmt", "yuv420p",
                    "-movflags", "+faststart",
                ]
            return video_args, "mp4", 5, aac_audio
        if format_name == "h265-mp4":
            if use_nvenc:
                video_args = VideoFastSave._nvenc_video_args("hevc_nvenc", settings)
            else:
                video_args = [
                    "-c:v", "libx265",
                    "-preset", settings["cpu_preset"],
                    "-crf", settings["cpu_crf"],
                    "-pix_fmt", "yuv420p",
                    "-movflags", "+faststart",
                ]
            return video_args, "mp4", 5, aac_audio
        if format_name == "h264_nvenc-mp4":
            return VideoFastSave._nvenc_video_args("h264_nvenc", settings), "mp4", 5, aac_audio
        if format_name == "h265_nvenc-mp4":
            return VideoFastSave._nvenc_video_args("hevc_nvenc", settings), "mp4", 5, aac_audio
        if format_name == "av1_nvenc-mp4":
            return VideoFastSave._nvenc_video_args("av1_nvenc", settings), "mp4", 5, aac_audio
        if format_name == "webm":
            return [
                "-c:v", "libvpx-vp9",
                "-crf", "20",
                "-b:v", "0",
                "-pix_fmt", "yuv420p",
            ], "webm", 6, ["-c:a", "libopus", "-b:a", "128k"]
        raise ValueError(f"Unsupported VideoFastSave format: {format_name}")

    def save_video(self, images, fps, quality, format, audio=None):
        from server import PromptServer, BinaryEventTypes
        import threading

        if images.shape[0] <= 1:
            return (images,)

        if images.shape[-1] > 3:
            images = images[..., :3]

        _t0 = time.monotonic()

        ffmpeg_exe, use_nvenc = _resolve_ffmpeg_exe(format)
        logger.debug("[VideoFastSave] ffmpeg_exe=%s, use_nvenc=%s, format=%s", ffmpeg_exe, use_nvenc, format)

        quality_settings = {
            "fast": {
                "nvenc_preset": "p1",
                "nvenc_cq": "23",
                "cpu_preset": "ultrafast",
                "cpu_crf": "23",
            },
            "balanced": {
                "nvenc_preset": "p4",
                "nvenc_cq": "20",
                "cpu_preset": "veryfast",
                "cpu_crf": "20",
            },
            "quality": {
                "nvenc_preset": "p7",
                "nvenc_cq": "18",
                "cpu_preset": "medium",
                "cpu_crf": "18",
            },
        }
        settings = quality_settings.get(quality, quality_settings["balanced"])

        num_frames, h, w = images.shape[0], images.shape[1], images.shape[2]

        # Build base ffmpeg args (streams chunks directly over stdin pipe, avoiding multi-GB raw temp files)
        base_args = [
            ffmpeg_exe,
            "-v",
            "error",
            "-f",
            "rawvideo",
            "-pix_fmt",
            "rgb24",
            "-s",
            f"{w}x{h}",
            "-r",
            str(fps),
            "-i",
            "-",
            "-n",
        ]

        video_args, ext, type_num, audio_args = self._build_encode_profile(format, settings, use_nvenc)
        audio_input = []
        file_audio = None

        from folder_paths import get_temp_directory, get_save_image_path

        # Prepare audio if present
        if audio is not None and audio_args:
            waveform = (
                audio.get("waveform", audio) if isinstance(audio, dict) else audio
            )
            sample_rate = (
                audio.get("sample_rate", 44100) if isinstance(audio, dict) else 44100
            )

            if waveform.dim() == 3:
                waveform = waveform[0]
            elif waveform.dim() == 1:
                waveform = waveform.unsqueeze(0)

            channels = waveform.shape[0]
            num_audio_samples = waveform.shape[-1]
            video_duration = num_frames / fps
            target_samples = int(video_duration * sample_rate)

            audio_np = waveform.cpu().numpy()
            if num_audio_samples > target_samples:
                audio_np = audio_np[:, :target_samples]
            elif num_audio_samples < target_samples:
                padding = np.zeros(
                    (channels, target_samples - num_audio_samples), dtype=audio_np.dtype
                )
                audio_np = np.concatenate([audio_np, padding], axis=1)

            rand = "%016x" % random.getrandbits(64)
            path = get_save_image_path("swarm_vfs_", get_temp_directory())[0]
            file_audio = os.path.join(path, f"swarm_vfs_{rand}_audio.wav")
            audio_int16 = (np.clip(audio_np.T, -1.0, 1.0) * 32767).astype(np.int16)
            with wave.open(file_audio, "wb") as wav_file:
                wav_file.setnchannels(channels)
                wav_file.setsampwidth(2)
                wav_file.setframerate(sample_rate)
                wav_file.writeframes(audio_int16.tobytes())
            audio_input = ["-i", file_audio]
        elif audio is None:
            audio_args = []

        # Build output file path
        rand2 = "%016x" % random.getrandbits(64)
        path = get_save_image_path("swarm_vfs_", get_temp_directory())[0]
        file_out = os.path.join(path, f"swarm_vfs_{rand2}.{ext}")

        def _stream_encode(cmd_args):
            proc = subprocess.Popen(
                cmd_args,
                stdin=subprocess.PIPE,
                stdout=subprocess.DEVNULL,
                stderr=subprocess.PIPE,
            )
            stderr_chunks = []

            def _drain_stderr():
                try:
                    if proc.stderr is not None:
                        stderr_chunks.append(proc.stderr.read())
                except Exception:
                    pass

            stderr_thread = threading.Thread(target=_drain_stderr, daemon=True)
            stderr_thread.start()
            try:
                for start in range(0, num_frames, 16):
                    chunk_u8 = np.ascontiguousarray(
                        (images[start : start + 16] * 255.0)
                        .clamp_(0, 255)
                        .to(torch.uint8)
                        .cpu()
                        .numpy()
                    )
                    proc.stdin.write(memoryview(chunk_u8).cast("B"))
            except (BrokenPipeError, OSError):
                pass
            finally:
                try:
                    if proc.stdin is not None:
                        proc.stdin.close()
                except Exception:
                    pass
            try:
                proc.wait(timeout=600)
            except subprocess.TimeoutExpired:
                proc.kill()
                proc.wait()
                stderr_thread.join(timeout=5)
                stderr_text = b"".join(stderr_chunks).decode("utf-8", errors="replace")
                return -1, f"ffmpeg timed out after 600s: {stderr_text}"
            stderr_thread.join(timeout=5)
            stderr_text = b"".join(stderr_chunks).decode("utf-8", errors="replace")
            return proc.returncode, stderr_text

        cmd = base_args + audio_input + video_args + audio_args + [file_out]
        logger.debug("[VideoFastSave] FFmpeg cmd: %s", " ".join(cmd))

        try:
            _t2 = time.monotonic()
            returncode, stderr_text = _stream_encode(cmd)
            logger.info(
                "[VideoFastSave] FFmpeg encoding: %.2fs (total %.2fs), returncode=%s",
                time.monotonic() - _t2,
                time.monotonic() - _t0,
                returncode,
            )

            if returncode != 0:
                logger.warning("[VideoFastSave] ffmpeg failed: %s", stderr_text)
                # Fallback: try CPU encoding if NVENC failed
                if use_nvenc and format != "webm":
                    logger.warning("[VideoFastSave] NVENC failed, falling back to CPU encoding")
                    if os.path.exists(file_out):
                        try:
                            os.remove(file_out)
                        except Exception as e:
                            logger.debug("[VideoFastSave] Failed to remove partial output '%s': %s", file_out, e)
                    cpu_format = "h264-mp4" if format in ("h264-mp4", "h264_nvenc-mp4") else "h265-mp4"
                    fallback_video_args, _, _, _ = self._build_encode_profile(cpu_format, settings, False)
                    fallback_cmd = (
                        base_args
                        + audio_input
                        + fallback_video_args
                        + (audio_args if audio is not None else [])
                        + [file_out]
                    )

                    returncode, stderr_text = _stream_encode(fallback_cmd)
                    if returncode != 0:
                        logger.error("[VideoFastSave] Fallback also failed: %s", stderr_text)
                        raise RuntimeError(f"VideoFastSave ffmpeg failed: {stderr_text}")
                else:
                    raise RuntimeError(f"VideoFastSave ffmpeg failed: {stderr_text}")

            # Read output file and send to SwarmUI server
            with open(file_out, "rb") as f:
                out_data = f.read()

            out = io.BytesIO()
            header = struct.pack(">I", type_num)
            out.write(header)
            out.write(out_data)
            out.seek(0)

            server = PromptServer.instance
            server.send_sync(
                "progress", {"value": 12346, "max": 12346}, sid=server.client_id
            )
            server.send_sync(
                BinaryEventTypes.PREVIEW_IMAGE, out.getvalue(), sid=server.client_id
            )

        finally:
            try:
                if os.path.exists(file_out):
                    os.remove(file_out)
            except Exception as e:
                logger.debug("[VideoFastSave] Failed to remove temp video '%s': %s", file_out, e)
            if file_audio:
                try:
                    if os.path.exists(file_audio):
                        os.remove(file_audio)
                except Exception as e:
                    logger.debug("[VideoFastSave] Failed to remove temp audio '%s': %s", file_audio, e)

        return (images,)


class VideoCacheCleanup:
    """
    Cleans up GPU/CPU model caches after video processing.
    Unloads all cached models, frees VRAM, and runs Python garbage collection.
    Should be placed as the last node in the workflow to ensure cleanup after output.
    """

    @classmethod
    def INPUT_TYPES(s):
        return {
            "required": {
                "images": ("IMAGE",),
            },
            "optional": {
                "unload_models": (
                    "BOOLEAN",
                    {
                        "default": True,
                        "tooltip": "Unload all cached models from VRAM.",
                    },
                ),
                "free_memory": (
                    "BOOLEAN",
                    {
                        "default": True,
                        "tooltip": "Free system RAM via garbage collection and soft CUDA cache release.",
                    },
                ),
                "only_if_dynamic": (
                    "BOOLEAN",
                    {
                        "default": False,
                        "tooltip": "When True, only unload models if ComfyUI currently has dynamic (comfy-aimdo) models loaded.",
                    },
                ),
            },
        }

    RETURN_TYPES = ("IMAGE",)
    FUNCTION = "cleanup"
    CATEGORY = "SwarmUI/video"
    DESCRIPTION = (
        "Clean up model caches after video processing. Unloads models and frees memory."
    )

    def cleanup(self, images, unload_models=True, free_memory=True, only_if_dynamic=False):
        if unload_models:
            try:
                import comfy.model_management as mm

                should_unload = True
                if only_if_dynamic:
                    loaded = getattr(mm, "current_loaded_models", None) or []
                    should_unload = any(
                        getattr(lm, "model", None) is not None
                        and callable(getattr(lm.model, "is_dynamic", None))
                        and lm.model.is_dynamic()
                        for lm in loaded
                    )
                if should_unload:
                    mm.unload_all_models()
                    mm.cleanup_models()
            except Exception as e:
                logger.warning("[VideoCacheCleanup] unload_models failed: %s", e)

        if free_memory:
            try:
                import gc
                import torch

                gc.collect()
                try:
                    import comfy.model_management as mm

                    mm.soft_empty_cache()
                except Exception:
                    if torch.cuda.is_available():
                        torch.cuda.empty_cache()
            except Exception as e:
                logger.warning("[VideoCacheCleanup] free_memory failed: %s", e)

        return (images,)


_DEFAULT_CAPTION_INSTRUCTION = (
    "Describe this video frame in one concise paragraph, as a prompt for a video generation model: "
    "the subjects and their appearance, clothing, pose and position, the setting, lighting, colors "
    "and camera framing. Output only the description."
)


_MAX_HTTP_RESPONSE_BYTES = 1_048_576


def _http_post_json(url, payload, timeout):
    import ipaddress
    import json
    import urllib.parse
    import urllib.request

    # urlopen also accepts schemes like file://, which would read local files.
    parsed = urllib.parse.urlparse(url)
    if parsed.scheme not in ("http", "https") or not parsed.hostname:
        raise ValueError(f"Unsupported URL in '{url}', use http or https with a valid host")
    try:
        ip = ipaddress.ip_address(parsed.hostname)
    except ValueError:
        ip = None
    if ip is not None and ip.is_link_local:
        raise ValueError(f"Link-local URL '{url}' is not permitted")

    req = urllib.request.Request(url, data=json.dumps(payload).encode("utf-8"),
                                 headers={"Content-Type": "application/json"}, method="POST")
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        raw = resp.read(_MAX_HTTP_RESPONSE_BYTES + 1)
        if len(raw) > _MAX_HTTP_RESPONSE_BYTES:
            raise ValueError("HTTP response exceeded 1 MiB limit")
        return json.loads(raw.decode("utf-8") or "{}")


def _image_to_png_b64(image, max_side=768):
    import base64

    frame = image[0] if image.dim() == 4 else image
    arr = (frame.clamp(0, 1).cpu().numpy() * 255).astype(np.uint8)
    pil = Image.fromarray(arr)
    if max(pil.size) > max_side:
        pil.thumbnail((max_side, max_side), Image.LANCZOS)
    buf = io.BytesIO()
    pil.save(buf, format="PNG")
    return base64.b64encode(buf.getvalue()).decode("ascii")


def _caption_ollama(base_url, model, instruction, image_b64, max_tokens, timeout):
    import urllib.error

    payload = {
        "model": model,
        "messages": [{"role": "user", "content": instruction, "images": [image_b64]}],
        "stream": False,
        "think": False,
        # Unload right after, so the video model gets its VRAM back.
        "keep_alive": 0,
        "options": {"num_predict": max_tokens},
    }
    try:
        result = _http_post_json(f"{base_url}/api/chat", payload, timeout)
    except urllib.error.HTTPError as e:
        if e.code != 400:
            raise
        # Older Ollama versions / models reject the 'think' field.
        payload.pop("think")
        result = _http_post_json(f"{base_url}/api/chat", payload, timeout)
    return (result.get("message") or {}).get("content", "")


def _caption_llamacpp(base_url, model, instruction, image_b64, max_tokens, timeout):
    payload = {
        "model": model,
        "messages": [{"role": "user", "content": [
            {"type": "text", "text": instruction},
            {"type": "image_url", "image_url": {"url": f"data:image/png;base64,{image_b64}"}},
        ]}],
        "max_tokens": max_tokens,
        "stream": False,
        "chat_template_kwargs": {"enable_thinking": False},
    }
    result = _http_post_json(f"{base_url}/v1/chat/completions", payload, timeout)
    choices = result.get("choices") or [{}]
    content = (choices[0].get("message") or {}).get("content", "")
    # Router mode: free the model's VRAM for the video model (best-effort, single servers lack this route).
    try:
        _http_post_json(f"{base_url}/models/unload", {"model": model}, 10)
    except Exception as e:
        logger.warning("[VideoAutoCaption] llama.cpp model unload failed: %s", e)
    return content


def _clean_caption(text):
    import re

    text = re.sub(r"<think>.*?</think>", "", text or "", flags=re.DOTALL)
    return " ".join(text.split()).strip().rstrip(".")


_caption_last_failed = {}


def _caption_cache_key(backend, server_url, model):
    return (backend, (server_url or "").strip().rstrip("/"), (model or "").strip())


class VideoAutoCaption:
    """
    Captions an image with a vision LLM served by Ollama or llama.cpp (llama-server),
    concatenates with the user prompt, encodes with CLIP, and returns conditioning.
    If the server fails, falls back to the plain prompt so the generation is not lost.
    """

    @classmethod
    def INPUT_TYPES(s):
        return {
            "required": {
                "image": ("IMAGE",),
                "prompt": ("STRING", {"default": "", "multiline": True}),
                "clip": ("CLIP",),
                "backend": (["ollama", "llamacpp"], {"default": "ollama"}),
                "server_url": ("STRING", {"default": "http://127.0.0.1:11434"}),
                "model": ("STRING", {"default": ""}),
            },
            "optional": {
                "instruction": ("STRING", {"default": _DEFAULT_CAPTION_INSTRUCTION, "multiline": True}),
                "max_tokens": ("INT", {"default": 256, "min": 32, "max": 2048}),
            }
        }

    RETURN_TYPES = ("CONDITIONING",)
    RETURN_NAMES = ("positive",)
    FUNCTION = "encode"
    CATEGORY = "SwarmUI/video"
    DESCRIPTION = "Caption an image with an Ollama / llama.cpp vision model, concatenate with prompt, encode with CLIP, return conditioning."

    @classmethod
    def IS_CHANGED(cls, image, prompt, clip, backend, server_url, model,
                   instruction=_DEFAULT_CAPTION_INSTRUCTION, max_tokens=256):
        key = _caption_cache_key(backend, server_url, model)
        if _caption_last_failed.get(key):
            return float("nan")
        return ""

    def encode(self, image, prompt, clip, backend, server_url, model,
               instruction=_DEFAULT_CAPTION_INSTRUCTION, max_tokens=256):
        import comfy.model_management as mm
        import gc

        model_name = (model or "").strip()
        base_url = (server_url or "").strip().rstrip("/")
        clean_instruction = (instruction or "").strip() or _DEFAULT_CAPTION_INSTRUCTION
        prompt = (prompt or "").strip()
        key = _caption_cache_key(backend, server_url, model)

        caption = ""
        if model_name:
            # The LLM server shares the GPU: offload ComfyUI models first so it can load.
            mm.unload_all_models()
            mm.soft_empty_cache()
            gc.collect()

            caption_fn = _caption_llamacpp if backend == "llamacpp" else _caption_ollama
            t0 = time.monotonic()
            try:
                logger.info("[VideoAutoCaption] Captioning with %s model '%s' at %s", backend, model_name, base_url)
                caption = _clean_caption(caption_fn(base_url, model_name, clean_instruction,
                                                    _image_to_png_b64(image), max_tokens, timeout=180))
                _caption_last_failed[key] = False
                logger.info("[VideoAutoCaption] Captioned with %s '%s' in %.2fs", backend, model_name, time.monotonic() - t0)
            except Exception as e:
                _caption_last_failed[key] = True
                logger.warning("[VideoAutoCaption] Caption failed (%s), using the section prompt only", e)
        else:
            _caption_last_failed[key] = False
            logger.debug("[VideoAutoCaption] No caption model selected, using the section prompt only")

        combined = f"{caption}. {prompt}" if caption and prompt else (caption or prompt)
        logger.debug("[VideoAutoCaption] Combined prompt: %s", combined)

        import nodes
        pos = nodes.CLIPTextEncode().encode(clip, combined)[0]
        return (pos,)


# Node mappings for ComfyUI
NODE_CLASS_MAPPINGS = {
    "VideoColorMatch": VideoColorMatch,
    "VideoTemporalBlend": VideoTemporalBlend,
    "VideoCrossFadeTransition": VideoCrossFadeTransition,
    "VideoBatch": VideoBatch,
    "EmptyLatentVideo": EmptyLatentVideo,
    "AudioCrossFade": AudioCrossFade,
    "VideoFastSave": VideoFastSave,
    "VideoCacheCleanup": VideoCacheCleanup,
    "VideoAutoCaption": VideoAutoCaption,
}

NODE_DISPLAY_NAME_MAPPINGS = {
    "VideoColorMatch": "Video Color Match (SwarmUI)",
    "VideoTemporalBlend": "Video Temporal Blend (SwarmUI)",
    "VideoCrossFadeTransition": "Video CrossFade Transition (SwarmUI)",
    "VideoBatch": "Video Batch (SwarmUI)",
    "EmptyLatentVideo": "Empty Latent Video (SwarmUI)",
    "AudioCrossFade": "Audio CrossFade (SwarmUI)",
    "VideoFastSave": "Video Fast Save (SwarmUI)",
    "VideoCacheCleanup": "Video Cache Cleanup (SwarmUI)",
    "VideoAutoCaption": "Video Auto Caption (SwarmUI)",
}
