using System;
using Orient.Mobile.Core;
using Xunit;

namespace Orient.Tests.Unit;

/// <summary>
/// The active-liveness engine must pass as soon as the real motion is seen over a stream of frames, and must NOT pass
/// on a held-still face. This is the logic that replaced the old single before/after snapshot (which failed even when
/// the employee moved). Device face-angle/eye reading is not covered here — only the pure decision logic.
/// </summary>
public class LivenessChallengeTests
{
    private static FaceObservation Face(double cx = 0.5, double cy = 0.5, double eye = 0.20,
        double? yaw = null, double? leftEye = null, double? rightEye = null)
        => new(DateTime.UtcNow, 1, cx, cy, eye, 0.9, yaw, leftEye, rightEye);

    [Fact]
    public void Head_turn_passes_on_real_yaw_change()
    {
        var c = new LivenessChallenge(LivenessMode.HeadTurn);
        Assert.False(c.Observe(Face(yaw: 1)));          // baseline, looking straight
        Assert.True(c.Observe(Face(yaw: 20)));          // turned ~19 deg -> pass immediately
    }

    [Fact]
    public void Held_still_face_never_passes()
    {
        var c = new LivenessChallenge(LivenessMode.HeadTurn);
        for (var i = 0; i < 20; i++)
            Assert.False(c.Observe(Face(yaw: 2)));      // identical frames = a held photo
        Assert.False(c.Passed);
    }

    [Fact]
    public void Head_turn_heuristic_needs_two_frames_so_single_frame_jitter_does_not_pass()
    {
        var c = new LivenessChallenge(LivenessMode.HeadTurn); // no yaw data -> centre/size heuristic
        Assert.False(c.Observe(Face(cx: 0.50)));              // baseline
        Assert.False(c.Observe(Face(cx: 0.62)));              // one big frame = possible jitter, not yet
        Assert.True(c.Observe(Face(cx: 0.63)));               // sustained -> pass
    }

    [Fact]
    public void Head_turn_heuristic_passes_on_size_change_move_closer()
    {
        var c = new LivenessChallenge(LivenessMode.HeadTurn);
        Assert.False(c.Observe(Face(eye: 0.20)));
        Assert.False(c.Observe(Face(eye: 0.24)));             // +20% eye distance, frame 1
        Assert.True(c.Observe(Face(eye: 0.24)));             // frame 2 -> pass
    }

    [Fact]
    public void Blink_passes_only_on_closed_then_open()
    {
        var c = new LivenessChallenge(LivenessMode.Blink);
        Assert.False(c.Observe(Face(leftEye: 0.9, rightEye: 0.9))); // eyes open
        Assert.False(c.Observe(Face(leftEye: 0.2, rightEye: 0.2))); // eyes closed
        Assert.True(c.Observe(Face(leftEye: 0.8, rightEye: 0.8)));  // open again -> blink
    }

    [Fact]
    public void Blink_does_not_pass_on_open_eyes_alone()
    {
        var c = new LivenessChallenge(LivenessMode.Blink);
        for (var i = 0; i < 10; i++)
            Assert.False(c.Observe(Face(leftEye: 0.95, rightEye: 0.95)));
    }

    [Fact]
    public void Blink_reports_unsupported_when_detector_gives_no_eye_data()
    {
        var c = new LivenessChallenge(LivenessMode.Blink);
        c.Observe(Face()); // no eye probabilities
        Assert.False(c.BlinkSupported);
    }

    [Fact]
    public void Any_mode_passes_on_either_a_blink_or_a_turn()
    {
        var byTurn = new LivenessChallenge(LivenessMode.Any);
        byTurn.Observe(Face(yaw: 0));
        Assert.True(byTurn.Observe(Face(yaw: 18)));

        var byBlink = new LivenessChallenge(LivenessMode.Any);
        byBlink.Observe(Face(leftEye: 0.9, rightEye: 0.9));
        byBlink.Observe(Face(leftEye: 0.1, rightEye: 0.1));
        Assert.True(byBlink.Observe(Face(leftEye: 0.9, rightEye: 0.9)));
    }

    [Fact]
    public void Losing_the_face_resets_accumulated_movement()
    {
        var c = new LivenessChallenge(LivenessMode.HeadTurn);
        c.Observe(Face(cx: 0.50));
        c.Observe(Face(cx: 0.62));                                   // one over-threshold frame
        Assert.False(c.Observe(new FaceObservation(DateTime.UtcNow, 0, 0, 0, 0, 0))); // face lost -> reset
        Assert.False(c.Observe(Face(cx: 0.62)));                    // counts as frame 1 again, not a pass
    }

    [Theory]
    [InlineData("head", LivenessMode.HeadTurn)]
    [InlineData("blink", LivenessMode.Blink)]
    [InlineData("any", LivenessMode.Any)]
    [InlineData("either", LivenessMode.Any)]
    [InlineData("", LivenessMode.HeadTurn)]
    [InlineData(null, LivenessMode.HeadTurn)]
    [InlineData("nonsense", LivenessMode.HeadTurn)]
    public void Mode_parser_maps_setting_values(string? value, LivenessMode expected)
        => Assert.Equal(expected, LivenessModeParser.Parse(value));
}
