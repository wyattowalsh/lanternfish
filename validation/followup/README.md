# Follow-up validation

Source checkpoint: `75c989c33ada85e6b543263dbb23f1c887a71089` (PR #3); upstream baseline `57983ce94864bae773ae591970175ea9d2bff4e0`. Evidence is separate from the application PR. Reproduce with .NET SDK 10.0.405 and Python 3 on Linux, using a clean checkout of each commit.

Run both portable test projects with `dotnet test -c Release` in the respective test project directories. This also supplies the portable reference assemblies and NuGet dependencies for the managed check. From this evidence directory, run:

```sh
source_root="$(realpath /path/to/clean/source-worktree)"
python3 managed-reference-check.py --source-root "$source_root" --out /tmp/lf-managed --package-cache /tmp/lf-packages
dotnet run -c Release --project catalog-harness/catalog-harness.csproj -p:SourceRoot="$source_root"
DOTNET_TieredCompilation=0 dotnet run -c Release --project queue-benchmark/queue-benchmark.csproj -p:SourceRoot="$source_root"
```

Use the candidate for the catalog harness and benchmark. The managed check is applicable to both revisions. Set `--nuget-root` if the test restore uses a nondefault package directory. The driver fetches version-pinned official NuGet packages and records their SHA-256 hashes. It invokes the real C# compiler with the project source lists, UWP references, Windows SDK unified metadata and MVVM source generator, including winmdobj compilation for the effect. Generated XAML fields are declarations only; InitializeComponent is a stub. This is **not** a Windows MSBuild/UWP, XAML, WinMDExp, C++, packaging, ILC, deployment or runtime test.

The catalog harness links the production MusicLibrary and related source with fake source/cache seams. Earlier failing scenarios and corrected logs are retained; the expanded eight-scenario harness passed, including 30 consecutive runs before the final source checkpoint was separately tested. The final portable receipt records 287 passes, zero failures or skips.

The benchmark measures row target selection, not ObservableCollection edits, media playback, complete app latency or Xbox memory. Baseline selection is adapted from upstream; PriorMatcher.cs is the preceding PR implementation with a namespace change. Candidate matching is built from the actual source project. Twelve deterministic scenarios check exact occurrence identity. Results report median microseconds and current-thread managed bytes. Baseline uses 7 timed iterations for small cases and 3 for large cases, versus 31 for the two indexed matchers, after warmup. The rejected two-dictionary experiment is retained for comparison; it is not part of the candidate source. Shared Linux timings are directional, not production-device predictions. The indexed-chain implementation lowers allocation relative to the preceding PR matcher on all tested reordered cases, with a measured CPU tradeoff for the 10,000-row duplicate-heavy case. Reordered cases can allocate more than upstream.

The mandatory Windows Debug x64 and Release x64 SideloadOnly builds (including ILC), plus rendered/controller and Xbox validation, remain outstanding.
