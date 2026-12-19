using System.Linq;
using ScreenShot_One_Avalonia;
using Xunit;

namespace ScreenShot_One_Avalonia.Tests
{
    /// <summary>Тести 3.5.0: кілька вирізок у відеоредакторі (VideoCutPlan).</summary>
    public class FeatureTests350
    {
        [Fact]
        public void Cuts_AreSortedMerged_AndResultComputed()
        {
            var plan = new VideoCutPlan();
            plan.Reset(90_000);
            Assert.True(plan.AddCut(47_000, 55_000));
            Assert.True(plan.AddCut(12_000, 20_500));
            Assert.Equal(new[] { (12_000.0, 20_500.0), (47_000.0, 55_000.0) }, plan.Cuts.ToArray());
            Assert.Equal(73_500, plan.ResultDurationMs);

            // Накладена вирізка зливається з сусідньою, а не дублюється
            Assert.True(plan.AddCut(50_000, 60_000));
            Assert.Equal(2, plan.Cuts.Count);
            Assert.Equal((47_000.0, 60_000.0), plan.Cuts[1]);

            // Шматки, що лишаються, — у порядку
            Assert.Equal(new[] { (0.0, 12_000.0), (20_500.0, 47_000.0), (60_000.0, 90_000.0) }, plan.KeptSegments().ToArray());
        }

        [Fact]
        public void TrimEdges_UndoAndRemove()
        {
            var plan = new VideoCutPlan();
            plan.Reset(60_000);
            Assert.True(plan.TrimEdges(10_000, 50_000));
            Assert.Equal(new[] { (0.0, 10_000.0), (50_000.0, 60_000.0) }, plan.Cuts.ToArray());
            Assert.True(plan.AddCut(20_000, 25_000));
            Assert.Equal(3, plan.Cuts.Count);

            Assert.True(plan.Undo()); // скасовано останню вирізку
            Assert.Equal(2, plan.Cuts.Count);
            Assert.True(plan.RemoveCut(0)); // повернули початок
            Assert.Equal(new[] { (50_000.0, 60_000.0) }, plan.Cuts.ToArray());
            Assert.True(plan.Undo());
            Assert.Equal(2, plan.Cuts.Count);
        }

        [Fact]
        public void Cuts_GuardAgainstEmptyVideo_AndTinyPieces()
        {
            var plan = new VideoCutPlan();
            plan.Reset(10_000);
            Assert.False(plan.AddCut(0, 10_000));       // від відео нічого б не лишилось
            Assert.False(plan.AddCut(5_000, 5_050));    // замала вирізка (випадковий клік)
            Assert.False(plan.HasCuts);
            Assert.False(plan.CanUndo);
        }

        [Fact]
        public void Preview_SkipsCuts()
        {
            var plan = new VideoCutPlan();
            plan.Reset(30_000);
            plan.AddCut(10_000, 15_000);
            Assert.Equal(15_000, plan.SkipTarget(12_000));
            Assert.Null(plan.SkipTarget(9_000));
            Assert.Null(plan.SkipTarget(15_000));
        }

        [Fact]
        public void Ffmpeg_ConcatsAllKeptPieces()
        {
            var kept = new[] { (0.0, 12_000.0), (20_500.0, 47_000.0), (60_000.0, 90_000.0) };
            string withAudio = VideoCutPlan.BuildFfmpegArgs("in.mp4", "out.mp4", kept, hasAudio: true);
            Assert.Contains("trim=start=20.5:end=47", withAudio);
            Assert.Contains("atrim=start=60:end=90", withAudio);
            Assert.Contains("[v0][a0][v1][a1][v2][a2]concat=n=3:v=1:a=1[v][a]", withAudio);
            Assert.Contains("-map \"[a]\"", withAudio);

            string silent = VideoCutPlan.BuildFfmpegArgs("in.mp4", "out.mp4", kept, hasAudio: false);
            Assert.DoesNotContain("atrim", silent);
            Assert.Contains("[v0][v1][v2]concat=n=3:v=1:a=0[v]", silent);
        }

        [Fact]
        public void Timeline_TickStep_IsRound()
        {
            Assert.Equal(10_000, CutTimeline.TickStepMs(90_000, 1200));   // 1:30 на широкій шкалі — кожні 10 с
            Assert.Equal(15_000, CutTimeline.TickStepMs(90_000, 700));    // на вужчій — кожні 15 с
            Assert.Equal(60_000, CutTimeline.TickStepMs(600_000, 1200));  // 10 хв — кожну хвилину
            Assert.Equal("01:02.5", VideoCutPlan.Format(62_500));
        }
    }
}
