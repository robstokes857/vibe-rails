# Bundled Git

Run `node vibestudio/build/prepare-git.mjs` in a clean checkout on the native
packaging runner with Node 24. The script verifies every download against a
SHA-256 digest before extraction and stages the payload in `vibestudio/build/git`.
It refuses to merge files into an existing payload. Keep this directory outside
the application archive so Git can run its helpers and find its templates.

| Package | Upstream | Entry point under the Git directory |
| --- | --- | --- |
| Windows x64 | [MinGit 2.56.1.windows.2](https://github.com/git-for-windows/git/releases/tag/v2.56.1.windows.2) | `cmd/git.exe` |
| macOS arm64 | [dugite-native 2.56.1-1](https://github.com/desktop/dugite-native/releases/tag/v2.56.1-1) | `bin/git` |
| Linux x64 | [dugite-native 2.56.1-1](https://github.com/desktop/dugite-native/releases/tag/v2.56.1-1) | `bin/git` |

With the Unix fallback, set `GIT_EXEC_PATH` to `libexec/git-core`,
`GIT_TEMPLATE_DIR` to `share/git-core/templates` and `GIT_CONFIG_SYSTEM` to
`etc/gitconfig` using absolute paths inside the package. The supplied config
includes `/etc/gitconfig`. Linux HTTPS clones require `libcurl.so.4` and the
system certificate store. Keep relative symlinks and executable bits intact.

When updating Git, review the upstream release assets and license changes,
then update the pinned digests, matching source revisions and tests together.
Verify `git init`, `git status` and a clone on a machine with no system Git.

## Distribution

Keep `VIBESTUDIO-GIT.txt`, all upstream notices and license texts with the
package. MinGit includes Git's license and an inventory under
`etc/package-versions.txt`. For macOS and Linux the build adds the license
texts for Git, dugite-native, Git LFS and Git Credential Manager.

Before public distribution, provide access to the complete corresponding
sources, including dependencies and build scripts where required by the
licenses. Use the release's matching revisions and package inventory to
assemble and verify this material alongside the installers. The links in
`VIBESTUDIO-GIT.txt` identify upstream projects. The build does not host a
source archive or issue a written source offer.
