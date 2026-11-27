import sys
import os
import pytest
import torch
import numpy as np

sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))

from video_concat_nodes import (
    VideoCrossFadeTransition,
    VideoTemporalBlend,
    VideoColorMatch,
    AudioCrossFade,
    VideoFastSave,
    VideoCacheCleanup,
    VideoAutoCaption,
    _clean_caption,
    _image_to_png_b64,
    _resolve_ffmpeg_exe,
    _http_post_json,
    _caption_ollama,
    _caption_llamacpp,
)


def make_video(frames=25, h=64, w=64, c=3, seed=42):
    gen = torch.Generator().manual_seed(seed)
    return torch.rand((frames, h, w, c), generator=gen)


class TestVideoCrossFadeTransition:
    def setup_method(self):
        self.node = VideoCrossFadeTransition()
        self.video_a = make_video(frames=25, seed=1)
        self.video_b = make_video(frames=25, seed=2)

    def test_exclude_overlap_output_length(self):
        trans = 12
        result = self.node.crossfade(self.video_a, self.video_b, trans, "crossfade", include_overlap=False)
        expected = 25 + 25 - trans
        assert result[0].shape[0] == expected

    def test_include_overlap_output_length(self):
        trans = 12
        result = self.node.crossfade(self.video_a, self.video_b, trans, "crossfade", include_overlap=True)
        expected = 25 + 25
        assert result[0].shape[0] == expected

    def test_exclude_overlap_non_transition_unchanged(self):
        trans = 12
        result = self.node.crossfade(self.video_a, self.video_b, trans, "crossfade", include_overlap=False)
        non_trans = 25 - trans
        torch.testing.assert_close(result[0][:non_trans], self.video_a[:non_trans])
        torch.testing.assert_close(result[0][non_trans + trans:], self.video_b[trans:])

    def test_crossfade_start_matches_a(self):
        trans = 12
        result = self.node.crossfade(self.video_a, self.video_b, trans, "crossfade", include_overlap=False)
        non_trans = 25 - trans
        torch.testing.assert_close(result[0][non_trans], self.video_a[non_trans])

    def test_crossfade_after_transition_matches_b(self):
        trans = 12
        result = self.node.crossfade(self.video_a, self.video_b, trans, "crossfade", include_overlap=False)
        non_trans = 25 - trans
        if 25 > trans:
            torch.testing.assert_close(result[0][non_trans + trans:], self.video_b[trans:])

    def test_fade_to_black_exclude_overlap_half_point(self):
        trans = 12
        result = self.node.crossfade(self.video_a, self.video_b, trans, "fade_to_black", include_overlap=False)
        mid = 25 - trans + trans // 2
        assert result[0][mid].max() < 0.5, "Mid-point of fade_to_black should be near black"

    def test_fade_to_black_include_overlap_half_point(self):
        trans = 12
        result = self.node.crossfade(self.video_a, self.video_b, trans, "fade_to_black", include_overlap=True)
        mid_idx = 25 - trans + trans // 2
        assert result[0][mid_idx].max() < 0.5, "Mid-point of fade_to_black (overlap) should be near black"

    def test_fade_to_black_include_overlap_t_ge_half(self):
        trans = 12
        result = self.node.crossfade(self.video_a, self.video_b, trans, "fade_to_black", include_overlap=True)
        base_idx = 25 - trans
        for i in range(trans // 2, trans):
            pixel = result[0][base_idx + i]
            expected_b = self.video_b[i] * ((i / trans - 0.5) * 2)
            torch.testing.assert_close(pixel, expected_b, atol=1e-6, rtol=1e-5)

    def test_fade_to_white_include_overlap_has_bright_frames(self):
        trans = 12
        result = self.node.crossfade(self.video_a, self.video_b, trans, "fade_to_white", include_overlap=True)
        mid_idx = 25 - trans + trans // 2
        assert result[0][mid_idx].min() > 0.8, "Mid-point of fade_to_white should be near white"

    def test_fade_to_white_include_overlap_t_ge_half(self):
        trans = 12
        result = self.node.crossfade(self.video_a, self.video_b, trans, "fade_to_white", include_overlap=True)
        base_idx = 25 - trans
        for i in range(trans // 2, trans, 3):
            pixel = result[0][base_idx + i]
            t = i / trans
            white = torch.ones_like(self.video_a[0])
            expected = white * (1 - (t - 0.5) * 2) + self.video_b[i] * ((t - 0.5) * 2)
            torch.testing.assert_close(pixel, expected, atol=1e-6, rtol=1e-5)

    def test_transition_clamped_to_shorter_video(self):
        short_b = make_video(frames=5, seed=2)
        trans = 12
        result = self.node.crossfade(self.video_a, short_b, trans, "crossfade", include_overlap=False)
        effective_trans = min(12, 25, 5)
        expected = 25 + 5 - effective_trans
        assert result[0].shape[0] == expected

    def test_dissolve_output_shape(self):
        result = self.node.crossfade(self.video_a, self.video_b, 12, "dissolve", include_overlap=False)
        assert result[0].shape == (25 + 25 - 12, 64, 64, 3)

    def test_single_frame_transition(self):
        result = self.node.crossfade(self.video_a, self.video_b, 1, "crossfade", include_overlap=False)
        assert result[0].shape[0] == 25 + 25 - 1

    def test_output_clamped_0_1(self):
        result = self.node.crossfade(self.video_a, self.video_b, 12, "crossfade", include_overlap=False)
        assert result[0].min() >= 0.0
        assert result[0].max() <= 1.0


class TestVideoTemporalBlend:
    def setup_method(self):
        self.node = VideoTemporalBlend()

    def test_zero_strength_no_change(self):
        video = make_video(frames=25)
        result = self.node.temporal_blend(video, 0.0, 12, "transition_only")
        torch.testing.assert_close(result[0], video)

    def test_transition_only_modifies_boundary_frames(self):
        video = make_video(frames=50)
        result = self.node.temporal_blend(video, 0.5, 12, "transition_only")
        mid = result[0][25]
        torch.testing.assert_close(mid, video[25], atol=1e-6, rtol=1e-4)

    def test_transition_only_output_shape(self):
        video = make_video(frames=25)
        result = self.node.temporal_blend(video, 0.5, 12, "transition_only")
        assert result[0].shape == video.shape

    def test_full_video_output_shape(self):
        video = make_video(frames=25)
        result = self.node.temporal_blend(video, 0.5, 12, "full_video")
        assert result[0].shape == video.shape

    def test_full_video_blends_all_frames(self):
        video = make_video(frames=25)
        result = self.node.temporal_blend(video, 0.5, 12, "full_video")
        assert not torch.allclose(result[0], video, atol=1e-6)

    def test_blend_frames_larger_than_video(self):
        video = make_video(frames=5)
        result = self.node.temporal_blend(video, 0.5, 12, "transition_only")
        assert result[0].shape == video.shape

    def test_preserves_float16_dtype(self):
        video = make_video(frames=10).half()
        result = self.node.temporal_blend(video, 0.5, 4, "transition_only")
        assert result[0].dtype == torch.float16


class TestVideoColorMatch:
    def setup_method(self):
        self.node = VideoColorMatch()

    def test_zero_strength_no_change(self):
        video = make_video(frames=10)
        ref = make_video(frames=5, seed=99)
        result = self.node.match_colors(video, ref, 0.0)
        torch.testing.assert_close(result[0], video)

    def test_output_shape_unchanged(self):
        video = make_video(frames=10)
        ref = make_video(frames=5, seed=99)
        result = self.node.match_colors(video, ref, 0.5)
        assert result[0].shape == video.shape

    def test_output_clamped(self):
        video = make_video(frames=10)
        ref = make_video(frames=5, seed=99)
        result = self.node.match_colors(video, ref, 1.0, blend_frames=0)
        assert result[0].min() >= 0.0
        assert result[0].max() <= 1.0

    def test_blend_frames_decay(self):
        video_a = make_video(frames=30, seed=1)
        ref = make_video(frames=5, seed=99)
        result = self.node.match_colors(video_a, ref, 0.8, blend_frames=10)
        first_frame_diff = (result[0][0] - video_a[0]).abs().mean()
        last_frame_diff = (result[0][-1] - video_a[-1]).abs().mean()
        assert first_frame_diff > last_frame_diff

    def test_full_strength_full_match(self):
        video = make_video(frames=10)
        ref = make_video(frames=5, seed=99)
        result = self.node.match_colors(video, ref, 1.0, blend_frames=0)
        assert not torch.allclose(result[0], video, atol=1e-4)


class TestAudioCrossFade:
    def setup_method(self):
        self.node = AudioCrossFade()

    def _make_audio(self, samples=44100, channels=1, freq=440, sr=44100):
        t = torch.linspace(0, samples / sr, samples)
        wave = (0.5 * torch.sin(2 * 3.14159 * freq * t)).unsqueeze(0)
        if channels > 1:
            wave = wave.repeat(channels, 1)
        return {"waveform": wave, "sample_rate": sr}

    def test_mono_crossfade_length(self):
        a = self._make_audio(samples=44100, channels=1)
        b = self._make_audio(samples=44100, channels=1, freq=880)
        result = self.node.crossfade(a, b, 882)
        expected_len = 44100 + 44100 - 882
        assert result[0]["waveform"].shape[-1] == expected_len

    def test_stereo_crossfade_length(self):
        a = self._make_audio(samples=44100, channels=2)
        b = self._make_audio(samples=44100, channels=2, freq=880)
        result = self.node.crossfade(a, b, 882)
        expected_len = 44100 + 44100 - 882
        assert result[0]["waveform"].shape[-1] == expected_len

    def test_zero_crossfade_samples(self):
        a = self._make_audio(samples=44100, channels=1)
        b = self._make_audio(samples=44100, channels=1, freq=880)
        result = self.node.crossfade(a, b, 0)
        torch.testing.assert_close(result[0]["waveform"], a["waveform"])

    def test_non_overlap_preserved(self):
        a = self._make_audio(samples=44100, channels=1)
        b = self._make_audio(samples=44100, channels=1, freq=880)
        crossfade = 882
        result = self.node.crossfade(a, b, crossfade)
        non_overlap = 44100 - crossfade
        result_wave = result[0]["waveform"]
        if result_wave.dim() == 2:
            result_wave = result_wave[0]
        a_wave = a["waveform"]
        if a_wave.dim() == 1:
            a_wave = a_wave.unsqueeze(0)
        torch.testing.assert_close(result_wave[:non_overlap], a_wave[0, :non_overlap], atol=1e-6, rtol=1e-5)

    def test_sample_rate_preserved(self):
        a = self._make_audio(samples=44100, channels=1)
        b = self._make_audio(samples=44100, channels=1, freq=880)
        result = self.node.crossfade(a, b, 882)
        assert result[0]["sample_rate"] == 44100

    def test_crossfade_exceeds_shorter_audio(self):
        a = self._make_audio(samples=100, channels=1)
        b = self._make_audio(samples=44100, channels=1, freq=880)
        result = self.node.crossfade(a, b, 88200)
        expected_len = 100 + 44100 - min(88200, 100, 44100)
        wave = result[0]["waveform"]
        if wave.dim() == 2:
            wave = wave[0]
        assert wave.shape[-1] == expected_len

    def test_stereo_preserves_channel_independence(self):
        a_left = torch.sin(torch.linspace(0, 2 * 3.14159 * 440, 44100)).unsqueeze(0)
        a_right = torch.sin(torch.linspace(0, 2 * 3.14159 * 880, 44100)).unsqueeze(0)
        a_wave = torch.cat([a_left, a_right], dim=0)
        a = {"waveform": a_wave, "sample_rate": 44100}

        b_left = torch.sin(torch.linspace(0, 2 * 3.14159 * 220, 44100)).unsqueeze(0)
        b_right = torch.sin(torch.linspace(0, 2 * 3.14159 * 660, 44100)).unsqueeze(0)
        b_wave = torch.cat([b_left, b_right], dim=0)
        b = {"waveform": b_wave, "sample_rate": 44100}

        result = self.node.crossfade(a, b, 882)
        out = result[0]["waveform"]

        assert out.shape[0] == 2, "Output should have 2 channels"

        left_diff = (out[0] - out[1]).abs().sum().item()
        assert left_diff > 0.1, "Left and right channels should be different (preserved stereo)"

    def test_mono_to_stereo_upmix(self):
        a = self._make_audio(samples=44100, channels=1)
        b = self._make_audio(samples=44100, channels=2, freq=880)
        result = self.node.crossfade(a, b, 882)
        out = result[0]["waveform"]
        assert out.shape[0] == 2, "Output should be stereo when one input is stereo"

    def test_stereo_non_overlap_preserved(self):
        a = self._make_audio(samples=44100, channels=2)
        b = self._make_audio(samples=44100, channels=2, freq=880)
        crossfade = 882
        result = self.node.crossfade(a, b, crossfade)
        non_overlap = 44100 - crossfade
        out = result[0]["waveform"]
        a_wave = a["waveform"]
        torch.testing.assert_close(out[:, :non_overlap], a_wave[:, :non_overlap], atol=1e-6, rtol=1e-5)

class TestSeamFixes:
    def test_color_match_constant_applies_to_all_frames(self):
        ref = make_video(frames=1, seed=5) * 0.5
        video = torch.cat([ref * 0 + ref, make_video(frames=20, seed=6) * 0.5]) + 0.3
        result = VideoColorMatch().match_colors(video, ref, 1.0, mode="constant", source_frames=1)[0]
        torch.testing.assert_close(result[0], ref[0].clamp(0, 1), atol=1e-4, rtol=1e-4)
        # Same shift on the last frame: no decay back to the original colors.
        shift_first = (video[0] - result[0]).mean()
        shift_last = (video[-1] - result[-1]).mean()
        assert abs(shift_first - shift_last) < 0.05

    def test_color_match_fade_out_leaves_last_frame_untouched(self):
        ref = make_video(frames=1, seed=5) * 0.5
        video = torch.cat([ref * 0 + ref, make_video(frames=20, seed=6) * 0.5]) + 0.3
        result = VideoColorMatch().match_colors(video, ref, 1.0, mode="fade_out", source_frames=1)[0]
        torch.testing.assert_close(result[0], ref[0].clamp(0, 1), atol=1e-4, rtol=1e-4)
        torch.testing.assert_close(result[-1], video[-1].clamp(0, 1), atol=1e-6, rtol=1e-5)

    def test_single_frame_overlap_drops_duplicate_frame(self):
        a = make_video(frames=10, seed=1)
        b = torch.cat([a[-1:], make_video(frames=9, seed=2)])
        result = VideoCrossFadeTransition().crossfade(a, b, 1, "crossfade", include_overlap=False)[0]
        assert result.shape[0] == 19
        torch.testing.assert_close(result[:10], a)
        torch.testing.assert_close(result[10:], b[1:])

    def test_seam_smoothing_only_touches_seam(self):
        a = make_video(frames=20, seed=1)
        b = make_video(frames=20, seed=2)
        plain = VideoCrossFadeTransition().crossfade(a, b, 1, "crossfade")[0]
        smooth = VideoCrossFadeTransition().crossfade(a, b, 1, "crossfade", seam_smooth_strength=0.5, seam_smooth_frames=3)[0]
        torch.testing.assert_close(smooth[:15], plain[:15])
        torch.testing.assert_close(smooth[24:], plain[24:])
        assert not torch.allclose(smooth[19:21], plain[19:21])

    def test_audio_trim_keeps_sync(self):
        sr = 24000
        a = {"waveform": torch.rand(1, 2, sr), "sample_rate": sr}
        b = {"waveform": torch.rand(1, 2, sr), "sample_rate": sr}
        out = AudioCrossFade().crossfade(a, b, 882, crossfade_seconds=0.02, trim_b_seconds=0.02)[0]
        # Total shortening = trim + crossfade = 0.04 s
        assert out["waveform"].shape[-1] == 2 * sr - int(0.04 * sr)

    def test_audio_hard_cut_drops_overlap(self):
        sr = 24000
        a = {"waveform": torch.ones(1, 2, sr), "sample_rate": sr}
        # The first 0.25 s of b repeat the end of a, like the overlap frames of a continuation.
        wave_b = torch.full((1, 2, sr), 0.5)
        wave_b[:, :, :sr // 4] = 0.0
        b = {"waveform": wave_b, "sample_rate": sr}
        out = AudioCrossFade().crossfade(a, b, 1, crossfade_seconds=0.0, trim_b_seconds=0.25)[0]["waveform"]
        # Same length as the joined video (give or take the single crossfade sample), and no overlap audio left.
        assert out.shape == (1, 2, 2 * sr - sr // 4 - 1)
        torch.testing.assert_close(out[0, :, :sr], torch.ones(2, sr))
        torch.testing.assert_close(out[0, :, sr:], torch.full((2, sr - sr // 4 - 1), 0.5))


class TestHttpPostJson:
    def test_rejects_file_scheme(self, tmp_path):
        target = tmp_path / "secret.json"
        target.write_text('{"leak": 1}')
        with pytest.raises(ValueError):
            _http_post_json(target.as_uri(), {}, 1)

    def test_rejects_empty_host_and_link_local(self):
        with pytest.raises(ValueError):
            _http_post_json("http:///api/chat", {}, 1)
        with pytest.raises(ValueError):
            _http_post_json("http://169.254.169.254/latest", {}, 1)

    def test_rejects_oversized_response(self, monkeypatch):
        import urllib.request

        class FakeResponse:
            def __enter__(self):
                return self

            def __exit__(self, *args):
                return False

            def read(self, n=-1):
                return b"x" * (1_048_576 + 1)

        monkeypatch.setattr(urllib.request, "urlopen", lambda req, timeout=None: FakeResponse())
        with pytest.raises(ValueError, match="1 MiB"):
            _http_post_json("http://127.0.0.1:11434/api/chat", {"ping": 1}, 1)


class TestVideoCrossFadeCudaAndEdgeCases:
    def test_zero_transition_concatenates(self):
        a = make_video(frames=6, h=16, w=16, seed=10)
        b = make_video(frames=4, h=16, w=16, seed=11)
        out = VideoCrossFadeTransition().crossfade(a, b, 0, "crossfade")[0]
        assert out.shape[0] == 10
        torch.testing.assert_close(out[:6], a)
        torch.testing.assert_close(out[6:], b)

    def test_smooth_seam_matches_reference(self):
        a = make_video(frames=12, h=16, w=16, seed=20)
        b = make_video(frames=12, h=16, w=16, seed=21)
        plain = VideoCrossFadeTransition().crossfade(a, b, 4, "crossfade")[0]
        smooth = VideoCrossFadeTransition().crossfade(
            a, b, 4, "crossfade", seam_smooth_strength=0.6, seam_smooth_frames=3
        )[0]
        # Reference explicit per-frame computation on plain copy
        ref = plain.clone()
        seam, strength, radius = 12, 0.6, 3
        for j in range(max(1, seam - radius), min(ref.shape[0] - 1, seam + radius)):
            dist = abs(j + 0.5 - seam)
            w = strength * 0.5 * max(0.0, 1.0 - dist / (radius + 0.5))
            ref[j] = plain[j] * (1 - w) + (plain[j - 1] + plain[j + 1]) * 0.5 * w
        torch.testing.assert_close(smooth, ref, atol=1e-6, rtol=1e-5)

    def test_mismatched_spatial_or_channel_shape_raises(self):
        a = make_video(frames=6, h=16, w=16, seed=1)
        b = make_video(frames=6, h=32, w=16, seed=2)
        with pytest.raises(ValueError, match="shape mismatch"):
            VideoCrossFadeTransition().crossfade(a, b, 2, "crossfade")

    @pytest.mark.skipif(not torch.cuda.is_available(), reason="CUDA required")
    def test_cuda_preserves_device_across_modes(self):
        a = make_video(frames=10, h=32, w=32, seed=1).cuda()
        b = make_video(frames=10, h=32, w=32, seed=2).cuda()
        node = VideoCrossFadeTransition()
        for mode in ("crossfade", "fade_to_black", "fade_to_white", "dissolve"):
            out = node.crossfade(a, b, 4, mode, seam_smooth_strength=0.4, seam_smooth_frames=2)[0]
            assert out.device.type == "cuda"
            assert out.shape[0] == 16

    @pytest.mark.skipif(not torch.cuda.is_available(), reason="CUDA required")
    def test_cuda_cpu_mixed_inputs_auto_transferred(self):
        a = make_video(frames=8, h=16, w=16, seed=3).cuda()
        b = make_video(frames=8, h=16, w=16, seed=4).cpu()
        out = VideoCrossFadeTransition().crossfade(a, b, 4, "crossfade")[0]
        assert out.device.type == "cuda"
        assert out.shape[0] == 12


class TestVideoColorMatchEdgeCases:
    def test_empty_batch_returns_input(self):
        empty = torch.empty((0, 8, 8, 3))
        ref = make_video(frames=4, h=8, w=8, seed=1)
        out = VideoColorMatch().match_colors(empty, ref, strength=0.8)[0]
        assert out.shape[0] == 0

    def test_1x1_resolution_no_nan(self):
        vid = make_video(frames=4, h=1, w=1, seed=5)
        ref = make_video(frames=1, h=1, w=1, seed=6)
        node = VideoColorMatch()
        for mode in ("decay", "constant", "fade_out"):
            out = node.match_colors(vid, ref, strength=0.7, mode=mode)[0]
            assert not torch.isnan(out).any(), f"NaN encountered in mode={mode}"
            assert not torch.isinf(out).any(), f"Inf encountered in mode={mode}"

    def test_single_frame_fade_out_keeps_original(self):
        vid = make_video(frames=1, h=16, w=16, seed=7)
        ref = make_video(frames=4, h=16, w=16, seed=8)
        out = VideoColorMatch().match_colors(vid, ref, strength=1.0, mode="fade_out")[0]
        torch.testing.assert_close(out, vid, atol=1e-6, rtol=1e-5)

    @pytest.mark.skipif(not torch.cuda.is_available(), reason="CUDA required")
    def test_cuda_auto_transfers_cpu_reference(self):
        vid = make_video(frames=6, h=16, w=16, seed=9).cuda()
        ref = make_video(frames=2, h=16, w=16, seed=10).cpu()
        out = VideoColorMatch().match_colors(vid, ref, strength=0.5, mode="constant")[0]
        assert out.device.type == "cuda"
        assert out.shape == vid.shape


class TestAudioCrossFadeEdgeCases:
    def test_non_multiple_channel_counts_2_vs_3(self):
        sr = 16000
        a = {"waveform": torch.ones(1, 2, sr), "sample_rate": sr}
        b = {"waveform": torch.full((1, 3, sr), 0.5), "sample_rate": sr}
        out_ab = AudioCrossFade().crossfade(a, b, 100)[0]["waveform"]
        out_ba = AudioCrossFade().crossfade(b, a, 100)[0]["waveform"]
        assert out_ab.shape == (1, 3, 2 * sr - 100)
        assert out_ba.shape == (1, 3, 2 * sr - 100)

    def test_preserves_3d_vs_2d_contract(self):
        sr = 16000
        a_3d = {"waveform": torch.ones(1, 2, sr), "sample_rate": sr}
        b_3d = {"waveform": torch.ones(1, 2, sr), "sample_rate": sr}
        out_3d = AudioCrossFade().crossfade(a_3d, b_3d, 100)[0]["waveform"]
        assert out_3d.dim() == 3
        assert out_3d.shape == (1, 2, 2 * sr - 100)

        a_2d = {"waveform": torch.ones(2, sr), "sample_rate": sr}
        b_2d = {"waveform": torch.ones(2, sr), "sample_rate": sr}
        out_2d = AudioCrossFade().crossfade(a_2d, b_2d, 100)[0]["waveform"]
        assert out_2d.dim() == 2
        assert out_2d.shape == (2, 2 * sr - 100)

    def test_mismatched_sample_rate_resamples(self):
        a = {"waveform": torch.ones(1, 1, 24000), "sample_rate": 24000}
        b = {"waveform": torch.ones(1, 1, 48000) * 0.5, "sample_rate": 48000}
        out = AudioCrossFade().crossfade(a, b, 240)[0]
        assert out["sample_rate"] == 24000
        assert out["waveform"].shape == (1, 1, 24000 + 24000 - 240)

    def test_empty_waveform_returns_non_empty_input(self):
        sr = 16000
        empty = {"waveform": torch.empty(1, 2, 0), "sample_rate": sr}
        valid = {"waveform": torch.ones(1, 2, 1000), "sample_rate": sr}
        assert AudioCrossFade().crossfade(empty, valid, 100)[0] is valid
        assert AudioCrossFade().crossfade(valid, empty, 100)[0] is valid

    def test_oversized_trim_keeps_at_least_one_sample(self):
        sr = 16000
        a = {"waveform": torch.ones(1, 2, sr), "sample_rate": sr}
        b = {"waveform": torch.full((1, 2, 100), 0.25), "sample_rate": sr}
        # trim = 2.0 s = 32000 samples > len(b) = 100 -> clamped to trim 99 samples, keeping 1 sample
        out = AudioCrossFade().crossfade(a, b, 10, crossfade_seconds=0.0, trim_b_seconds=2.0)[0]["waveform"]
        assert out.shape[-1] == sr  # sr + 1 - 1 = sr

    @pytest.mark.skipif(not torch.cuda.is_available(), reason="CUDA required")
    def test_cuda_auto_transfers_cpu_audio(self):
        sr = 16000
        a = {"waveform": torch.ones(1, 2, sr, device="cuda"), "sample_rate": sr}
        b = {"waveform": torch.full((1, 2, sr), 0.5), "sample_rate": sr}
        out = AudioCrossFade().crossfade(a, b, 160)[0]["waveform"]
        assert out.device.type == "cuda"


class TestVideoFastSaveAndCacheCleanup:
    @pytest.mark.parametrize("fmt", ["h264-mp4", "h265-mp4", "h264_nvenc-mp4", "h265_nvenc-mp4", "av1_nvenc-mp4"])
    def test_mp4_profiles_include_faststart(self, fmt):
        settings = {"nvenc_preset": "p4", "nvenc_cq": "20", "cpu_preset": "veryfast", "cpu_crf": "20"}
        for nvenc in (True, False):
            vargs, ext, _, _ = VideoFastSave._build_encode_profile(fmt, settings, nvenc)
            assert ext == "mp4"
            assert "-movflags" in vargs
            idx = vargs.index("-movflags")
            assert vargs[idx + 1] == "+faststart"

    def test_webm_omits_faststart_and_preserves_custom_ffmpeg(self):
        settings = {"nvenc_preset": "p4", "nvenc_cq": "20", "cpu_preset": "veryfast", "cpu_crf": "20"}
        vargs, ext, _, _ = VideoFastSave._build_encode_profile("webm", settings, False)
        assert ext == "webm"
        assert "-movflags" not in vargs
        exe, use_nvenc = _resolve_ffmpeg_exe("webm", ffmpeg_path="/custom/ffmpeg")
        assert exe == "/custom/ffmpeg"
        assert use_nvenc is False

    def test_unknown_format_raises_value_error(self):
        settings = {"nvenc_preset": "p4", "nvenc_cq": "20", "cpu_preset": "veryfast", "cpu_crf": "20"}
        with pytest.raises(ValueError, match="Unsupported VideoFastSave format"):
            VideoFastSave._build_encode_profile("invalid-fmt", settings, False)

    def test_save_video_rgba_1d_audio_fallback_failure_and_timeout(self, monkeypatch, tmp_path):
        import io
        import subprocess
        import types
        import video_concat_nodes as vcn

        server_mod = types.ModuleType("server")
        server_mod.PromptServer = types.SimpleNamespace(
            instance=types.SimpleNamespace(client_id="c1", send_sync=lambda *a, **kw: None)
        )
        server_mod.BinaryEventTypes = types.SimpleNamespace(PREVIEW_IMAGE=1)
        fp_mod = types.ModuleType("folder_paths")
        fp_mod.get_temp_directory = lambda: str(tmp_path)
        fp_mod.get_save_image_path = lambda prefix, temp_dir: (str(tmp_path), prefix, 0, "", prefix)
        monkeypatch.setitem(sys.modules, "server", server_mod)
        monkeypatch.setitem(sys.modules, "folder_paths", fp_mod)
        monkeypatch.setattr(vcn, "_resolve_ffmpeg_exe", lambda fmt, ffmpeg_path=None: ("ffmpeg", True))

        recorded_cmds = []

        class FakeProcFail:
            def __init__(self, cmd, **kwargs):
                recorded_cmds.append(cmd)
                self.stdin = io.BytesIO()
                self.stderr = io.BytesIO(b"nvenc error")
                self.returncode = 1

            def wait(self, timeout=None):
                return self.returncode

            def kill(self):
                pass

        monkeypatch.setattr(subprocess, "Popen", FakeProcFail)

        rgba_images = make_video(frames=4, h=8, w=8, c=4, seed=1)
        audio_1d = torch.zeros(1600)
        with pytest.raises(RuntimeError, match="VideoFastSave ffmpeg failed"):
            VideoFastSave().save_video(rgba_images, 24.0, "fast", "h264-mp4", audio=audio_1d)

        # Verify RGBA was trimmed to rgb24 and fallback ran with audio args (no Tensor bool crash)
        assert len(recorded_cmds) == 2
        assert "-c:a" in recorded_cmds[1]

        kill_calls = {"killed": 0, "waited": 0}

        class FakeProcTimeout:
            def __init__(self, cmd, **kwargs):
                self.stdin = io.BytesIO()
                self.stderr = io.BytesIO(b"stalled")
                self.returncode = None

            def wait(self, timeout=None):
                kill_calls["waited"] += 1
                if timeout is not None:
                    raise subprocess.TimeoutExpired(cmd="ffmpeg", timeout=timeout)
                self.returncode = -9
                return -9

            def kill(self):
                kill_calls["killed"] += 1

        monkeypatch.setattr(vcn, "_resolve_ffmpeg_exe", lambda fmt, ffmpeg_path=None: ("ffmpeg", False))
        monkeypatch.setattr(subprocess, "Popen", FakeProcTimeout)
        with pytest.raises(RuntimeError, match="timed out after 600s"):
            VideoFastSave().save_video(rgba_images, 24.0, "fast", "webm")
        assert kill_calls["killed"] == 1
        assert kill_calls["waited"] == 2

    def test_cache_cleanup_defaults_unload_and_run_soft_empty(self, monkeypatch):
        defaults = VideoCacheCleanup.INPUT_TYPES()["optional"]
        assert defaults["unload_models"][1]["default"] is True
        assert defaults["free_memory"][1]["default"] is True

        called = {"soft": 0, "unload": 0}

        class DummyMM:
            @staticmethod
            def soft_empty_cache():
                called["soft"] += 1

            @staticmethod
            def unload_all_models():
                called["unload"] += 1

            @staticmethod
            def cleanup_models():
                pass

        import types
        comfy_pkg = types.ModuleType("comfy")
        comfy_pkg.model_management = DummyMM
        monkeypatch.setitem(sys.modules, "comfy", comfy_pkg)
        monkeypatch.setitem(sys.modules, "comfy.model_management", DummyMM)

        vid = make_video(frames=2, h=8, w=8, seed=1)
        out = VideoCacheCleanup().cleanup(vid)
        assert out[0] is vid
        assert called["unload"] == 1
        assert called["soft"] == 1

        called["soft"] = 0
        called["unload"] = 0
        out2 = VideoCacheCleanup().cleanup(vid, unload_models=False, free_memory=True)
        assert out2[0] is vid
        assert called["unload"] == 0
        assert called["soft"] == 1

        called["soft"] = 0
        called["unload"] = 0
        DummyMM.current_loaded_models = [types.SimpleNamespace(model=types.SimpleNamespace(is_dynamic=lambda: False))]
        VideoCacheCleanup().cleanup(vid, unload_models=True, free_memory=False, only_if_dynamic=True)
        assert called["unload"] == 0

        DummyMM.current_loaded_models = [types.SimpleNamespace(model=types.SimpleNamespace(is_dynamic=lambda: True))]
        VideoCacheCleanup().cleanup(vid, unload_models=True, free_memory=False, only_if_dynamic=True)
        assert called["unload"] == 1


class TestVideoAutoCaption:
    def test_clean_caption_strips_think_whitespace_and_period(self):
        raw = "<think>let me inspect\nmultiple lines</think>  A cat   running fast.  "
        assert _clean_caption(raw) == "A cat running fast"
        assert _clean_caption(None) == ""

    def test_image_to_png_b64_downscales_and_decodes(self):
        import base64
        from PIL import Image
        import io

        big = torch.zeros((1, 1024, 512, 3))
        b64 = _image_to_png_b64(big, max_side=256)
        raw = base64.b64decode(b64)
        img = Image.open(io.BytesIO(raw))
        assert img.format == "PNG"
        assert max(img.size) <= 256

    def test_encode_handles_none_inputs_without_server_call(self, monkeypatch):
        import types

        captured = {}

        class DummyCLIPTextEncode:
            def encode(self, clip, text):
                captured["text"] = text
                return ([["cond", {"text": text}]],)

        comfy_pkg = types.ModuleType("comfy")
        comfy_pkg.model_management = types.SimpleNamespace(
            unload_all_models=lambda: None,
            soft_empty_cache=lambda: None,
        )
        nodes_mod = types.ModuleType("nodes")
        nodes_mod.CLIPTextEncode = DummyCLIPTextEncode
        monkeypatch.setitem(sys.modules, "comfy", comfy_pkg)
        monkeypatch.setitem(sys.modules, "comfy.model_management", comfy_pkg.model_management)
        monkeypatch.setitem(sys.modules, "nodes", nodes_mod)

        img = make_video(frames=1, h=8, w=8, seed=1)
        out = VideoAutoCaption().encode(
            image=img,
            prompt="  a sunlit park  ",
            clip=object(),
            backend="ollama",
            server_url=None,
            model=None,
            instruction=None,
        )
        assert captured["text"] == "a sunlit park"
        assert out[0][0][1]["text"] == "a sunlit park"

    def test_caption_ollama_normal_and_http_400_retry(self, monkeypatch):
        import urllib.error
        import video_concat_nodes as vcn

        calls = []

        def fake_post(url, payload, timeout):
            calls.append((url, dict(payload)))
            if len(calls) == 1:
                raise urllib.error.HTTPError(url, 400, "Bad Request", None, None)
            return {"message": {"content": "A sunny garden."}}

        monkeypatch.setattr(vcn, "_http_post_json", fake_post)
        res = _caption_ollama("http://127.0.0.1:11434", "llava", "desc", "b64", 128, 30)
        assert res == "A sunny garden."
        assert len(calls) == 2
        assert "think" in calls[0][1]
        assert "think" not in calls[1][1]

    def test_caption_llamacpp_unloads_and_tolerates_unload_error(self, monkeypatch):
        import video_concat_nodes as vcn

        calls = []

        def fake_post(url, payload, timeout):
            calls.append((url, payload))
            if url.endswith("/models/unload"):
                raise RuntimeError("route not supported")
            return {"choices": [{"message": {"content": "Neon street at dusk"}}]}

        monkeypatch.setattr(vcn, "_http_post_json", fake_post)
        res = _caption_llamacpp("http://127.0.0.1:8080", "qwen-vl.gguf", "desc", "b64", 128, 30)
        assert res == "Neon street at dusk"
        assert len(calls) == 2
        assert calls[1][0].endswith("/models/unload")

    def test_encode_is_changed_tracks_server_failures(self, monkeypatch):
        import math
        import types
        import video_concat_nodes as vcn

        class DummyCLIPTextEncode:
            def encode(self, clip, text):
                return ([["cond", {"text": text}]],)

        comfy_pkg = types.ModuleType("comfy")
        comfy_pkg.model_management = types.SimpleNamespace(
            unload_all_models=lambda: None,
            soft_empty_cache=lambda: None,
        )
        nodes_mod = types.ModuleType("nodes")
        nodes_mod.CLIPTextEncode = DummyCLIPTextEncode
        monkeypatch.setitem(sys.modules, "comfy", comfy_pkg)
        monkeypatch.setitem(sys.modules, "comfy.model_management", comfy_pkg.model_management)
        monkeypatch.setitem(sys.modules, "nodes", nodes_mod)

        img = make_video(frames=1, h=8, w=8, seed=1)

        monkeypatch.setattr(vcn, "_caption_ollama", lambda *a, **kw: (_ for _ in ()).throw(RuntimeError("offline")))
        out_fail = VideoAutoCaption().encode(
            image=img, prompt="walking", clip=object(),
            backend="ollama", server_url="http://127.0.0.1:11434", model="qwen3-vl",
        )
        assert out_fail[0][0][1]["text"] == "walking"
        changed_fail = VideoAutoCaption.IS_CHANGED(
            img, "walking", object(), "ollama", "http://127.0.0.1:11434", "qwen3-vl"
        )
        assert math.isnan(changed_fail)

        monkeypatch.setattr(vcn, "_caption_ollama", lambda *a, **kw: "A dog on grass.")
        out_ok = VideoAutoCaption().encode(
            image=img, prompt="walking", clip=object(),
            backend="ollama", server_url="http://127.0.0.1:11434", model="qwen3-vl",
        )
        assert out_ok[0][0][1]["text"] == "A dog on grass. walking"
        changed_ok = VideoAutoCaption.IS_CHANGED(
            img, "walking", object(), "ollama", "http://127.0.0.1:11434", "qwen3-vl"
        )
        assert changed_ok == ""

