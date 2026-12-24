using FabricTools.Ui;
using Spectre.Console;

namespace FabricTools.Tests;

[Collection(SerialConsoleTests.Name)]
public class ActivityStatusTests
{
    private const string EraseToEnd = "\u001b[0J";
    private const string ShowCursor = "\u001b[?25h";

    [Fact]
    public void BatchProgress_AdvanceAndSkip()
    {
        using var scope = new ConsoleScope();
        var progress = new BatchProgress(3);
        using (ActivityStatus.Busy("start"))
        {
            progress.Advance("a");
            Assert.Equal("1 of 3 · a", ActivityStatus.CurrentMessage);
            progress.SkipPlanned();
            progress.Advance("b");
            Assert.Equal("2 of 2 · b", ActivityStatus.CurrentMessage);
            progress.SkipPlanned();
            Assert.Equal(2, progress.Total);
        }
    }

    [Fact]
    public void BatchProgress_PlanExtraRaisesTotal()
    {
        var progress = new BatchProgress(1);
        progress.PlanExtra();
        progress.PlanExtra(0);
        progress.PlanExtra(2);
        Assert.Equal(4, progress.Total);
    }

    [Fact]
    public void Update_OutsideBusyIsNoop()
    {
        using var scope = new ConsoleScope();
        ActivityStatus.Update("ignored");
        Assert.Null(ActivityStatus.CurrentMessage);
        Assert.Equal(string.Empty, scope.Err.Output);
    }

    [Fact]
    public void Busy_NonTerminalPrintsEachDistinctMessageOnce()
    {
        using var scope = new ConsoleScope();
        using (ActivityStatus.Busy("notebook: downloading…"))
        {
            ActivityStatus.Update("notebook: downloading…");
            ActivityStatus.Update("notebook: writing…");
            ActivityStatus.SetPercent(50);
        }

        Assert.Equal(["notebook: downloading…", "notebook: writing…"], scope.Err.Lines);
        Assert.Null(ActivityStatus.CurrentMessage);
    }

    [Fact]
    public void Busy_NestedRestoresParentMessage()
    {
        using var scope = new ConsoleScope(live: true);
        using (ActivityStatus.Busy("outer"))
        {
            using (ActivityStatus.Busy("inner"))
            {
                Assert.Equal("inner", ActivityStatus.CurrentMessage);
            }

            Assert.Equal("outer", ActivityStatus.CurrentMessage);
            Assert.EndsWith("outer", scope.Live!.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void SetPercent_SuffixesWithoutChangingMessage()
    {
        using var scope = new ConsoleScope(live: true);
        using (ActivityStatus.Busy("deploying…"))
        {
            ActivityStatus.SetPercent(42);
            Assert.EndsWith("deploying… 42%", scope.Live!.ToString(), StringComparison.Ordinal);
            Assert.Equal("deploying…", ActivityStatus.CurrentMessage);
            ActivityStatus.SetPercent(null);
            Assert.EndsWith("deploying…", scope.Live!.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void SetPercent_OutsideBusyIsNoop()
    {
        using var scope = new ConsoleScope(live: true);
        ActivityStatus.SetPercent(10);
        Assert.Equal(string.Empty, scope.Live!.ToString());
    }

    [Fact]
    public void SetAside_DrawsUnderSpinnerAndRedrawsInPlace()
    {
        using var scope = new ConsoleScope(live: true);
        using (ActivityStatus.Busy("working…"))
        {
            ActivityStatus.WarnAside("Use --target.");
            Assert.NotNull(ActivityStatus.CurrentAside);
            var output = System.Text.RegularExpressions.Regex.Replace(scope.Live!.ToString(), @"\u001b\[[0-9;]*m", string.Empty);
            Assert.Contains("Warning", output, StringComparison.Ordinal);
            Assert.Contains("Use --target.", output, StringComparison.Ordinal);

            ActivityStatus.Update("still working…");

            // Spinner + 3 panel lines drawn: the redraw moves up 3 rows before erasing.
            Assert.Contains("\r\u001b[3A" + EraseToEnd, scope.Live.ToString(), StringComparison.Ordinal);

            ActivityStatus.ClearAside();
            Assert.Null(ActivityStatus.CurrentAside);
        }
    }

    [Fact]
    public void SetAside_OutsideBusyPrintsOnce()
    {
        using var scope = new ConsoleScope();
        ActivityStatus.SetAside(new Text("note"));
        ActivityStatus.SetAside(null);
        Assert.Equal(["note"], scope.Err.Lines);
    }

    [Fact]
    public void Clear_StopsSpinnerAndLaterUpdatesAreSilent()
    {
        using var scope = new ConsoleScope(live: true);
        using (ActivityStatus.Busy("working…"))
        {
            ActivityStatus.Clear();
            var stopped = scope.Live!.ToString();
            ActivityStatus.Update("after clear…");
            Assert.Equal(stopped, scope.Live.ToString());
            Assert.Equal("after clear…", ActivityStatus.CurrentMessage);
        }
    }

    [Fact]
    public void Stop_ErasesBlockWithoutAdvancingLine()
    {
        using var scope = new ConsoleScope(live: true);
        using (ActivityStatus.Busy("working…"))
        {
        }

        var output = scope.Live!.ToString();
        Assert.EndsWith("\r" + EraseToEnd + ShowCursor, output, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', output);
    }

    [Theory]
    [InlineData("error")]
    [InlineData("warn")]
    [InlineData("info")]
    [InlineData("success")]
    public void Panels_ClearActiveSpinner(string kind)
    {
        using var scope = new ConsoleScope(live: true);
        using (ActivityStatus.Busy("working…"))
        {
            Action print = kind switch
            {
                "error" => () => Panels.Error("x"),
                "warn" => () => Panels.Warn("x"),
                "info" => () => Panels.Info("x"),
                _ => () => Panels.Success("x"),
            };
            print();
            Assert.EndsWith(ShowCursor, scope.Live!.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void RunSwatch_ZeroWaitsPrintsSteps()
    {
        using var scope = new ConsoleScope();
        ActivityStatus.RunSwatch([0, 0, 0]);
        Assert.Equal(
        [
            "1 of 3 · debug: connecting (Example)…",
            "2 of 3 · debug: loading (Example)…",
            "3 of 3 · debug: deploying (Example)…",
        ],
            scope.Err.Lines);
    }

    [Fact]
    public void RunSwatch_TicksPercent()
    {
        using var scope = new ConsoleScope(live: true);
        ActivityStatus.RunSwatch([0, 0, 0.001], percentInterval: 0.0001);
        var output = scope.Live!.ToString();
        Assert.Contains("deploying (Example)… 0%", output, StringComparison.Ordinal);
        Assert.Contains("deploying (Example)… 100%", output, StringComparison.Ordinal);
    }
}
