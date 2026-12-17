# Browse retention and playback queue verification for PR #3

The input is [the preceding draft](https://github.com/wyattowalsh/lanternfish/commit/fa769d396dd8874175e10d080921e17ed0d375f8). The tested [application revision](https://github.com/wyattowalsh/lanternfish/commit/67b4b2c5975fd094b1987c0d3907907409911a03) has tree `ee250fa7067c7c79e94e1de02766f7570ab7573a`. [Results](receipts/results.json) include both tree IDs. A later HANDOFF edit does not change the code. The reported symptom is an exit while gaming on Xbox One S. Its cause is still unknown.

## What changed and why

- **Browse.** Dropping the catalog previously left rows from every visited tab reachable through LibraryViewModel. On entering the background, only collapsed Albums, Artists and Songs projections are detached. The selected projection, jump bar, personal data and playback queue survive. An evicted tab rebuilds the next time it is selected. This trades some work on reopening that tab for lower retention during gameplay. A large selected tab can still hold many tracks.
- **Active rows.** Refreshing an existing Songs list now waits for the complete result. A partial snapshot used to remove later rows before re-adding them. First load still streams progress. Reconciliation preserves surviving occurrences by source and track ID, updates tags and playback targets, and avoids lookup tables for a common prefix followed by a pure append or truncation. The page checks focus after a projection is populated. The jump bar walks keys without a full temporary list and keeps grapheme handling for non-ASCII or potentially combined initials.
- **Queue.** Each lazy occurrence owns its resolution state. Its event target no longer points back to its media item or the player. An ordered walk uses the existing candidates directly. A move preserves the request. Removal, runtime replacement, queue replacement and disposal retire it. Guards stop publication and additional source attempts after outstanding work returns. A running native request can still finish. The managed row is available before a synchronous autoplay callback. The full native queue and the platform's look-ahead remain in use.
- **Diagnostics.** Debug output includes event-driven memory samples. [IL inspection](receipts/trace.txt) found six calls and seven marker strings in the managed Debug assembly, zero in Release. No timer, persisted log or network reporting was added.

## Results on Linux x64

| Check | Previous | Published |
| --- | ---: | ---: |
| Portable Release tests, zero skipped | 290/290 | 290/290 |
| [Browse](../presentation-followup/view-harness/BrowseCases.cs) | [3/14](receipts/browse-before.txt) | [14/14](receipts/browse-published.txt) |
| [Playback lifetime](../presentation-followup/playback-harness/LifetimeCases.cs) | [3/17](receipts/lifetime-before.txt) | [17/17](receipts/lifetime-published.txt) |
| Earlier scenarios, 18 view, 10 playback, 8 catalog, 6 USB and 2 probe | 44/44 | 44/44 |
| Managed C# 9 reference checks | [6/6](receipts/managed-before.json) | [6/6](receipts/managed-published.json) |

The published source also passed eight extra Browse runs, 20 playback lifetime runs and 20 earlier playback runs in fresh processes. Each output matched its primary run. Cases include seeded sequences of 300 queue edit steps and 24 duplicate-heavy catalog refreshes. Compiler warning messages and multiplicities matched between revisions. Compilation used 138 app files, five effect files, the MVVM generator and 341 synthetic XAML fields. This does not compile XAML, export WinMD, build native C++, run .NET Native or package the app.

| Managed fixture | Previous | Published |
| --- | ---: | ---: |
| Inactive row objects still reachable after hide | [20,002](receipts/browse-before.txt) | [0](receipts/browse-published.txt) |
| Cached switch back to 20,000 Songs, allocated bytes | [6,007,064](receipts/browse-cost-before.txt) | [3,696](receipts/browse-cost-published.txt) |
| 1,000 single-candidate bindings, allocated bytes | [352,000](receipts/single-before.txt) | [144,000](receipts/single-published.txt) |
| 1,000 two-candidate bindings, allocated bytes | [1,016,000](receipts/queue-cost-before.txt) | [144,000](receipts/queue-cost-published.txt) |
| Playback-list IndexOf calls within those two-candidate bindings | 1,000 | 0 |
| Rebuild 1,001-item two-candidate queue, allocated bytes | 241,392 | 232,496 |

The retention fixture visits one album, one artist and 20,000 songs, selects Playlists, backgrounds the app and drops the index. It checks weak references after forced collection while explicitly keeping the view model alive. Separate tests retain a binder after removal and check whether it roots the old media item or disposed engine. Collection is forced only by tests. Row counts cannot be converted to console memory savings. Real XAML containers, media objects and platform caches may hold additional references.

Allocation figures are medians of nine runs after one warmup, tiered compilation disabled, using GC.GetAllocatedBytesForCurrentThread. Sources return synchronously during the measured operations. Both binding fixtures use an eager start and 1,000 lazy items with successful first candidates. Setup excludes the input track arrays. Both cached navigation tests require zero song collection mutations. These are test-thread allocations, excluding native memory, decoder buffers, storage, network, layout and GPU costs. The view harness uses the real view models and catalog with a UI continuation pump and fake services. The playback harness substitutes the native list, events, storage and player. The tests cannot validate every native callback order, audible timing or focus.

## Reproduce

Use clean worktrees at the two commits above and a checkout of this validation branch. Run from this directory for each worktree with SOURCE_ROOT set to its absolute path. Use .NET SDK 10.0.405, Python 3 and restored packages or NuGet access. The two new suites intentionally exit 1 on the previous source. The IL check is specific to the published source.

```bash
set -eu
root="$(cd "$SOURCE_ROOT" && pwd)"
out="$(mktemp -d)"
dotnet test "$root/Lanternfish.Personal.Tests" -c Release
dotnet test "$root/Lanternfish.Player.Logic.Tests" -c Release
dotnet run -c Release --project ../followup/catalog-harness/catalog-harness.csproj -p:SourceRoot="$root" -p:BaseOutputPath="$out/catalog/"
dotnet build -m:1 -c Release ../usb-followup/usb-harness/usb-harness.csproj -p:SourceRoot="$root" -o "$out/usb"
dotnet "$out/usb/usb-harness.dll"
dotnet "$out/usb/usb-harness.dll" --probe-only
python3 ../followup/managed-reference-check.py --source-root "$root" --out "$out/managed" --package-cache "$out/packages"
export DOTNET_TieredCompilation=0
for name in playback view; do
  dotnet build -m:1 -c Release "../presentation-followup/$name-harness/$name-harness.csproj" -p:SourceRoot="$root" -o "$out/$name"
  dotnet "$out/$name/$name-harness.dll"
done
dotnet "$out/view/view-harness.dll" --browse-cost
dotnet "$out/playback/playback-harness.dll" --measure
dotnet "$out/playback/playback-harness.dll" --queue-cost
if [ "$(git -C "$root" rev-parse HEAD)" = fa769d396dd8874175e10d080921e17ed0d375f8 ]; then
  rc=0
  dotnet "$out/view/view-harness.dll" --browse || rc=$?
  test "$rc" = 1
  rc=0
  dotnet "$out/playback/playback-harness.dll" --lifetime || rc=$?
  test "$rc" = 1
else
  dotnet "$out/view/view-harness.dll" --browse
  dotnet "$out/playback/playback-harness.dll" --lifetime
  dotnet run --file TraceCheck.cs -- "$out/managed"
fi
```

## Hardware decision

1. Build both Debug x64 and Release x64 SideloadOnly on Windows for the exact source above. Check XAML, WinMD export, native renderer, both ILC stages, packaging and installed package identity. Follow the [project's deployment cautions](https://github.com/wyattowalsh/lanternfish/blob/67b4b2c5975fd094b1987c0d3907907409911a03/AGENTS.md). The earlier hosted runner never reached a build.
2. On a compatible test console, compare the same game launch with the same source, queue, settings and build type on each revision. Repeat once with Songs selected and once after visiting all catalog tabs and switching to Playlists. Record app usage, the reported incoming limit, playback, process presence and exit diagnostics at game launch, track changes, sustained play and return. Compare repeated runs. Keep retail and developer-mode evidence separate.
3. In Debug, capture lines beginning with `[BackgroundMemory]`. Usage and limits are bytes. A limit-change sample includes the incoming limit. The post-trim sample precedes any later collection or asynchronous release. Previous execution state alone cannot diagnose why a process exited. Correlate with platform termination or exception records. Validate actual gameplay separately on Release without an attached debugger.
4. On return, check selection, controller and keyboard focus, scrolling, jump targets, accents, duplicates, renamed tracks, long titles, empty/error states and artwork. Test USB, remote and mixed sources, rapid queue edits, failure and retry, repeat, shuffle, SMTC, gapless transitions and EQ. Continue the [full integration checklist](../presentation-followup/README.md#remaining-release-checks). Keep the pull request in draft for unexplained exits, incorrect playback, retained memory growth or lost focus.
