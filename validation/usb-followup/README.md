# USB and lifecycle follow-up: PR #3

**Previous PR revision:** `bdbb9615ef4ec565b57491be0927284e23d802b5`
**Published source:** `2641fcef6d0d32078dba368813326661cc871f6d`
**Source tree:** `a41bbe11cb473c5ee622bb856a446e3535f10b4b`

The source changes snapshot local-file tags into managed values and group tracks once per index; only requested album pages are materialized, and album track retrieval uses a keyed lookup. A per-source build gate prevents a new generation from walking the drive while canceled storage I/O still drains. Caller cancellation detaches only that caller; the last waiter retires abandoned work, and background invalidation always retires it. Onboarding waits for a visible root page. Disk artwork reads use the opened stream's size and a bounded read; readers no longer delete a possibly in-progress zero-byte file or mutate the writer's entry count.

The source-linked USB harness compiles the actual LocalFileSource, LocalFileRef, LocalFileUri, model and source contracts. Its fake storage adapters exercise the managed orchestration only, not Windows filesystem, device, driver or native memory behavior.

## Reproduce

Use .NET SDK 10.0.405, a clean checkout of each revision, and the previous evidence's catalog harness and managed reference driver. From this directory:

```sh
source_root="$(realpath /path/to/clean/source-worktree)"
dotnet run -c Release --project usb-harness/usb-harness.csproj -p:SourceRoot="$source_root"
dotnet test "$source_root/Lanternfish.Personal.Tests" -c Release
dotnet test "$source_root/Lanternfish.Player.Logic.Tests" -c Release
dotnet run -c Release --project ../followup/catalog-harness/catalog-harness.csproj -p:SourceRoot="$source_root"
python3 ../followup/managed-reference-check.py --source-root "$source_root" --out /tmp/lf-managed --package-cache /tmp/lf-packages
```

The expanded USB harness fails five of six checks on the previous published PR (exit 1) and passes all six on the new published source (exit 0). On the local candidate with byte-identical Git tree, all six passed 30 consecutive executions (180 scenarios); the newly published source was separately rerun and passed.

The benchmark uses `--query-only` and `DOTNET_TieredCompilation=0`, 15 alternating fresh-process repetitions per revision after the index build. Fixture: 2,000 files in 200 albums; 10 pages of 20 albums and 200 album-track lookups. The baseline exits 1 intentionally because the no-repeated-tag-reads assertion fails, after recording the metrics. Build each harness separately against the pinned source root (use distinct output directories). Measure query time and managed allocations on the synchronous fake-storage path, not the initial indexing cost or WinRT/Xbox memory. Raw logs and medians/ranges are retained. The group lookup adds resident managed references, so the allocation reduction during queries is not an equivalent reduction in total residency. Actual native-handle and memory improvement require real measurements.

## Verification boundary

The portable Release tests and eight catalog scenarios passed at the published source revision. The real C# 9 reference driver passed all six invocations for previous and published source in both symbol modes; warning-message multisets match. XAML names are synthesized, compiler dependencies are real pinned UWP/Windows SDK references, and the actual MVVM generator runs. This is not native Windows/UWP, XAML, WinMDExp, C++, packaging, ILC or deployment proof. USB access, compressed artwork read/decode, onboarding activation/prelaunch, native playback and real-console memory/audio continuity still require hardware/integration validation. No release or merge is implied.
