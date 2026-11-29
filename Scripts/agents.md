# Scripts - Agent Notes

## Install scripts

The published install commands (`README.md`, the VS Code extension's ABOUT.md, the update
message in `VibeRails/Program.cs`, viberails.ai) fetch
`https://github.com/robstokes857/vibe-rails/releases/latest/download/install.ps1` and
`/install.sh`. Older versions print the raw GitHub URLs of this directory on `main`, so the
copies here must keep working. The scripts are **not** bundled into the
app build output — `deploy/prepare-binaries.ps1` copies the lowercase
`VibeRails/scripts/` directory (git hook scripts), not this `Scripts/` directory.

`release.yml` publishes both scripts as release assets, stamping the release's tag
into the single empty `$ReleaseTag = ""` / `RELEASE_TAG=""` line. Keep that line as it is;
the stamp step fails the release if it cannot find it. The stamped copy installs exactly
its own release, and the copy on `main` installs the latest.
Keep `install.ps1` ASCII: GitHub serves release assets as `application/octet-stream`, and
Windows PowerShell 5.1's `irm` decodes that as ISO-8859-1, so the banner is stored as Base64.
`ReleaseSupplyChainTests` enforces both and checks that the banner matches `install.sh`'s.
`Assert-PublisherSignature` and `Assert-PayloadMatchesCatalog` in `install.ps1` are
self-contained on purpose: release.yml extracts them by name and runs them on the signed
catalog and the packaged archive. Keep their names, or update the list in release.yml
(`ReleaseSupplyChainTests` checks the two agree). `$LastReleaseIdWithoutCatalog` is a
one-time cutoff for releases that predate `vb-win-x64.cat`; never raise it.

After modifying an install script here, there are no copies to sync: viberails.ai shows the
commands above and no longer serves its own copies (VIBE-234). Note that both scripts also
install the bundled model assets (`Models/<Name>/`) into `~/.vibe_rails/models/<name>/` through one function
(`Install-BundledModelAssets` / `install_model_assets`): BertV2 is required, and the search
re-ranker (`Reranker`, VIBE-258) is optional so the copy on `main` still installs releases that
predate it. `deploy/local_deploy.ps1` loads the same PowerShell function by name. Keep that step in
sync across `install.ps1` and `install.sh` when changing model handling.

## Other scripts

- `deploy.ps1` — thin wrapper that forwards to `deploy/deploy.ps1`.
- `download-bert-model.ps1` / `download-bert-model.sh` — manual fallback helpers to
  fetch the BertV2 ONNX model + vocab (release packages already bundle them). They pin the
  commit that last changed `VibeRails/Models/BertV2` and verify SHA-256 hashes of the git
  blobs. Update the ref and the hashes together when the model changes;
  `ReleaseSupplyChainTests` compares the hashes with the checked-in files.
- `download-reranker-model.ps1` / `download-reranker-model.sh` — the same fallback for the
  search re-ranker. They download `cross-encoder/ms-marco-TinyBERT-L2-v2` from Hugging Face at
  the pinned revision (not a vibe-rails commit) and verify the upstream model and vocabulary
  hashes. Update the revision, the hashes and `VibeRails/Models/Reranker/LICENSE.txt` together;
  `ReleaseSupplyChainTests` checks all three against the checked-in files.
- `test-vscode-extension-smoke.ps1` — smoke test for the VS Code extension.

---

*Last checked: 2026-08-06T18:21:17Z by opencode (glm-5.2)*
