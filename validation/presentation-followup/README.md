# Background playback and browsing verification for PR #3

The comparison uses the [previous PR head](https://github.com/wyattowalsh/lanternfish/commit/d769210040537acebea60c9cf70f61925da70884) and [published application source](https://github.com/wyattowalsh/lanternfish/commit/5fe703f6a661f6a9bcf886f6973950b44a8cad4a). Both trees and package hashes are recorded in [results](receipts/results.json) and the [managed compiler receipt](receipts/managed-published.json). The harnesses live outside the app and add no shipping dependencies.

## What changed

- The album, artist and search pages cancel work on hide or disposal. Visible controls can keep their row identities while giving up decoded art. The artist track list continues at the interrupted album. The Artist Info request holds weak image references and stable cache keys, so a history entry by itself cannot pin the simulated images. Track Info and Artist Info stay cache-only.
- A delayed spinner can no longer outlive search results. Completed sections keep their expansion across a game. Only outstanding sources restart after a partial render. If no Songs section existed when the render deadline elapsed, the first late match adds it below existing sections. A source timeout leaves local matches usable.
- Artist grouping normalizes each spelling once per pass and builds summaries only for matching display names during search. An alias that normalizes to an existing group preserves its first display name and all albums. The two-field match avoids a temporary array per album.
- Catalog work loses publication rights under the registry lock. Cancellation callbacks run after unlocking. Injecting a throwing callback previously interrupted background cleanup. A second test makes a callback wait for a worker to re-enter the source registry. USB probes also reject results superseded by a new index or a newer probe.
- A replacement queue or disposal invalidates in-flight starts, inserts and lazy bindings. An insertion index is bounded again after every asynchronous resolve. A successful sole candidate that is already the primary needs neither a ranked lookup table nor a scan of the playback list. Ordered fallback, local file binding, eager start and runtime swaps have separate checks. The generation changes on queue replacement or disposal, never on entering the background.

## Executed checks

| Check | Previous | Published source |
| --- | ---: | ---: |
| Personal Release | 75/75 | 76/76 |
| Player Logic Release | 212/212 | 214/214 |
| Existing catalog scenarios | 8/8 | 8/8 |
| Existing USB scenarios | 6/6 | 6/6 |
| [View models and cancellation](view-harness/Program.cs) | [2/18](receipts/view-before.txt) | [18/18](receipts/view-published.txt) |
| [Managed playback orchestration](playback-harness/Program.cs) | [4/10](receipts/playback-before.txt) | [10/10](receipts/playback-published.txt) |
| [USB probe races](../usb-followup/usb-harness/Program.cs) | [0/2](receipts/probe-before.txt) | [2/2](receipts/probe-published.txt) |
| C# reference compiler invocations | 6/6 | 6/6 |

The 30 new scenarios target suspected failures. Their results give regression evidence, not an estimate of failure rates among users. The identical candidate tree also passed five consecutive runs of all 18 view and cancellation cases and 25 runs each of the 10 playback and two probe cases. The published Git checkout was tested separately. The portable suites had no failures or skipped tests. Compiler warning messages and multiplicities matched across the two revisions.

## Managed measurements

| Fixture | Previous | Published source |
| --- | ---: | ---: |
| Additional album requests while hidden, interrupted on album 2 of 64 | 62 | 0 |
| Added track rows while hidden | 63 | 0 |
| Median temporary bytes per search, 20,000 albums and 2,000 artists | [10,106,136](receipts/measure-before.txt) | [1,112,160](receipts/measure-published.txt) |
| Median temporary bytes per 1,000 successful single-source binder calls | [1,056,000](receipts/binder-before.txt) | [352,000](receipts/binder-published.txt) |
| Playback-list IndexOf calls inside those 1,000 bindings | 1,000 | 0 |

One warmup and nine measurements per revision and fixture, tiered compilation disabled, Linux x64 with SDK 10.0.405. Allocation is measured with GC.GetAllocatedBytesForCurrentThread. The search fixture uses a single-thread pump, immediate fake source and the real debounce, grouping, ranking and render code. Each measured query must produce one artist and ten albums. Initial catalog creation is excluded. The playback fixture uses a 1,001-item queue with an eager start and synchronous fake URI results. It exercises the production binding delegate on 1,000 lazy items, including identical fake argument and completion-object costs. Item lookup counts cover binding only. The playback list still has full length. The benchmark does not measure an end-to-end player, other threads, retained memory, native allocations, or audio latency.

## Reproduce

Use two clean Git worktrees at the linked source revisions, with SDK 10.0.405, Python 3, and NuGet access or a populated cache. Run from this directory for each tree with a distinct output directory outside the source. The previous revision intentionally exits with status 1 for the new regression cases. Inspect every result even if one harness reports failures.

```bash
source_root="$(realpath /path/to/source-worktree)"
out="$(mktemp -d)"
dotnet test "$source_root/Lanternfish.Personal.Tests" -c Release
dotnet test "$source_root/Lanternfish.Player.Logic.Tests" -c Release
dotnet run -c Release --project ../followup/catalog-harness/catalog-harness.csproj -p:SourceRoot="$source_root"
dotnet build -m:1 -c Release ../usb-followup/usb-harness/usb-harness.csproj -p:SourceRoot="$source_root" -o "$out/usb"
dotnet "$out/usb/usb-harness.dll"
dotnet "$out/usb/usb-harness.dll" --probe-only
dotnet build -m:1 -c Release view-harness/view-harness.csproj -p:SourceRoot="$source_root" -o "$out/view"
dotnet "$out/view/view-harness.dll"
dotnet build -m:1 -c Release playback-harness/playback-harness.csproj -p:SourceRoot="$source_root" -o "$out/playback"
dotnet "$out/playback/playback-harness.dll"
DOTNET_TieredCompilation=0 dotnet "$out/view/view-harness.dll" --measure
DOTNET_TieredCompilation=0 dotnet "$out/playback/playback-harness.dll" --measure
python3 ../followup/managed-reference-check.py --source-root "$source_root" --out "$out/managed" --package-cache "$out/packages"
```

The managed check uses real UWP 6.2.14 and Windows SDK 10.0.26100.1 references and CommunityToolkit.Mvvm 8.2.2. It compiles C# 9 under Debug and Release symbols, with synthetic declarations for 341 XAML fields. The published app includes 138 registered C# source files and five effect sources. The view harness links the real view models, catalog and foreground state. Its UI, artwork cache, storage, history, transport and sources are substitutes. The playback harness links PlaybackEngine, Track and the portable Personal project. Its list, event timing, source, storage and media objects are controlled substitutes. It cannot establish WinRT event ordering, audio output, native memory, thread safety of all simultaneous edits or gapless operation.

## Remaining release checks

1. Build Debug x64 and Release x64 SideloadOnly on Windows, retaining XAML, C++, packaging and both Release ILC stage logs. Use the published application revision above. The historical runner probe on this validation branch targets an older commit.
2. Compare the previous and published packages on the same console, game, source, queue and settings. Record the actual launch or termination state, memory usage and reported limit across game launch, track transitions, and return. Separate app termination from a source error, pause or stalled transition. Capture exceptions and platform diagnostics without credentials or media URLs.
3. Repeat from a large artist during Tracks loading, a pending search, expanded search, album, each info page, Home, Browse and Now Playing. Verify focus, expansion, art restore, empty/error states, memory across repeated returns, and renderer retirement. Check the monogram fallback after a cold cache miss.
4. Test native USB, remote and mixed queues. Cover rapid replacement, insert/remove while resolving, lazy bind after a move, failure and fallback during a game, repeat, shuffle, gapless, EQ, SMTC and USB unplug/replug. Pause a rollout for regressions or unexplained exits. Keep native buffering and traversal policy unchanged until measurements identify the cause.

No native package, Xbox run, rendered UI evidence, crash attribution or release approval is implied.
