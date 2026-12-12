# PR #3 independent verification receipts

The workflow on this branch is intentionally separate from the contribution. The first matrix run and second no-action runner probe failed before recording job steps, so they are not build results.

- Baseline: `57983ce94864bae773ae591970175ea9d2bff4e0`
- Initial candidate: `4ee6883d13bc010e9af18db1b0f1672259cc69ef`
- Tested corrected candidate: `e66f36e5ed517afde93b30b72fcf0fe7509d7528`
- SDK: .NET 10.0.405, Ubuntu 24.04 x64.

The receipt JSON records counters and hashes of actual TRX files; the console logs and harness source are also retained. The harness links production MusicLibrary, AlbumMerger, AlbumKey, model and source interface files. It replaces only the external storage, UI scheduling and source/track-cache boundaries. It cannot validate Windows/Xbox integration.

To reproduce with a clean checkout of the tested commit:

```sh
git clone https://github.com/wyattowalsh/lanternfish.git
cd lanternfish
git worktree add --detach ../lanternfish-tested e66f36e5ed517afde93b30b72fcf0fe7509d7528
git switch validation/perf-pr3
dotnet test ../lanternfish-tested/Lanternfish.Personal.Tests/Lanternfish.Personal.Tests.csproj -c Release
dotnet test ../lanternfish-tested/Lanternfish.Player.Logic.Tests/Lanternfish.Player.Logic.Tests.csproj -c Release
dotnet run --project validation/catalog-harness/catalog-harness.csproj -c Release -p:SourceRoot="$(realpath ../lanternfish-tested)"
```

For UWP verification use the workflow's Windows build procedure and update its candidate SHA to the desired PR head after runner availability is restored. A complete merge gate also requires rendering/controller and console evidence.

CI receipts: [initial matrix](https://github.com/wyattowalsh/lanternfish/actions/runs/48926442951), [runner probe](https://github.com/wyattowalsh/lanternfish/actions/runs/48927521335).
