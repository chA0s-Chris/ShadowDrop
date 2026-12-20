# CLI Guide

The ShadowDrop CLI (`shadowdrop`) encrypts files locally, uploads the
ciphertext, creates shares, and downloads and decrypts shared content. Run
`shadowdrop --help` or `shadowdrop <command> --help` for the full option
reference; this guide covers installation, configuration, and the common
workflows.

## Installation

The supported installers detect the operating system and CPU architecture,
and, on Linux, the system libc. They download the matching release binary,
verify it against `CHECKSUMS.sha256`, and replace an existing user-scoped
installation. Linux defaults to the primary glibc assets unless musl is
positively detected. Set `SHADOWDROP_INSTALLER_LIBC` to `glibc` or `musl` to
override Linux detection; the setting is ignored on macOS.

On Linux and macOS, install the latest stable release to `~/.local/bin`:

```bash
curl -fsSL https://get.shadowdrop.net/install.sh | sh
```

Pass options after `sh -s --` to override the install directory:

```bash
curl -fsSL https://get.shadowdrop.net/install.sh | sh -s -- --install-dir "$HOME/bin"
```

On Windows PowerShell 5.1 or PowerShell 7, install the latest stable release to
`$env:LOCALAPPDATA\ShadowDrop\bin`:

```powershell
iwr -useb https://get.shadowdrop.net/install.ps1 | iex
```

Plain `iwr ... | iex` cannot pass parameters. Use scriptblock invocation for a
custom install directory:

```powershell
& ([scriptblock]::Create((iwr -useb https://get.shadowdrop.net/install.ps1))) -InstallDir "$env:USERPROFILE\Tools\ShadowDrop"
```

The installers warn if the destination is absent from the current `PATH`. Add
the Unix default for the current shell with
`export PATH="$HOME/.local/bin:$PATH"`, or the Windows default with
`$env:PATH = "$env:LOCALAPPDATA\ShadowDrop\bin;$env:PATH"`.

For manual installation, download the binary for your platform from the
[GitHub releases](https://github.com/chA0s-Chris/ShadowDrop/releases). Each
release ships single-file native binaries named
`shadowdrop-<version>-<platform>`. The primary Linux downloads are
`linux-x64` and `linux-arm64` for glibc distributions; `linux-musl-x64` and
`linux-musl-arm64` support musl distributions. Releases also include
`osx-x64`, `osx-arm64`, `win-x64`, and `win-arm64` (Windows binaries end in
`.exe`), plus a `CHECKSUMS.sha256` file. Verify the exact binary against its
manifest entry before installing it as `shadowdrop` or `shadowdrop.exe`:

```bash
ASSET=shadowdrop-<version>-linux-x64
grep "  ${ASSET}$" CHECKSUMS.sha256 | sha256sum -c -
```

On macOS, use the matching `osx-*` asset and replace `sha256sum` with
`shasum -a 256`. On Windows, compare the manifest's exact asset entry with:

```powershell
# Confirm the hash matches the CHECKSUMS.sha256 entry for this file:
(Get-FileHash "shadowdrop-<version>-win-x64.exe" -Algorithm SHA256).Hash.ToLower()
```

### Running in a container

When installing a binary is not an option — a locked-down workstation, no
writable directory on `PATH`, or a CI job that would rather pull an image than
fetch and verify a release asset — run the CLI from its published image:

```bash
docker run --rm \
  --volume "$PWD:/data" \
  --user "$(id -u):$(id -g)" \
  --env SHADOWDROP_SERVER_URL --env SHADOWDROP_UPLOAD_TOKEN \
  chaos/shadowdrop-cli:1 upload report.pdf
```

The image is published on Docker Hub as
[`chaos/shadowdrop-cli`](https://hub.docker.com/r/chaos/shadowdrop-cli) for
`linux/amd64` and `linux/arm64`, and carries the same version and floating
`latest`/`MAJOR`/`MAJOR.MINOR` tags as the server image. The CLI is the image's
entrypoint, so commands and options are passed straight to `docker run`.

Its working directory is `/data`. Mounting your working directory there means
relative paths and default destinations behave as they do locally:

```bash
docker run --rm --volume "$PWD:/data" --user "$(id -u):$(id -g)" \
  chaos/shadowdrop-cli:1 download "https://drop.example.com/d/qHxI_…" --share-key 5f4a…
# writes ./report.pdf on the host
```

Two differences from a local installation are worth knowing before you hit them:

- **Pass `--user "$(id -u):$(id -g)"` whenever you mount a volume.** Without it
  the container runs as uid `1654`, and every file it writes lands in your
  working directory owned by that uid instead of by you.
- **`--interactive` requires `docker run -it`.** The guided prompts need a TTY;
  without one they have nothing to read from.

Configuration precedence is unchanged. Environment variables are usually the
most convenient source in a container; to use an existing config file instead,
mount it read-only at `/home/app/.config/shadowdrop/config.json`.

The image ships without a shell or package manager, which keeps its attack
surface small but means you cannot open a shell inside it to investigate a mount
or permission problem — inspect paths and ownership from the host instead.

Update by pulling a newer tag. The image sets `SHADOWDROP_NO_UPDATE_CHECK=1`, so
the automatic notification described in
[Automatic update notifications](#automatic-update-notifications) never fires;
an explicit `shadowdrop update` still reports the latest release, but the
installer command it prints is not how you update a container.

## Updating the CLI

`shadowdrop update` queries the official
[GitHub releases](https://github.com/chA0s-Chris/ShadowDrop/releases) for the
latest stable release (drafts and prereleases are never advertised), compares
it with the installed version, and exits zero after a successful check:

```bash
shadowdrop update
# installed-version:1.4.0
# latest-version:1.5.0
# update-status:update-available
# update-command:curl -fsSL https://get.shadowdrop.net/install.sh | sh -s -- --install-dir '/home/alice/.local/bin'
```

When a newer release exists, the output includes the official installer
invocation for the current platform (`install.ps1` on Windows, `install.sh`
on Linux/macOS — the same scripts as in [Installation](#installation)). The
printed command pins the installer's `--install-dir`/`-InstallDir` to the
directory of the currently running binary, so installations that chose a
custom install directory are updated in place rather than gaining a second
copy in the default location. The CLI never downloads, executes, or replaces
its own binary; run the printed command yourself to update. If the release
lookup times out, fails, or returns malformed data, a diagnostic is written
to stderr and the command exits nonzero.

### Automatic update notifications

After an ordinary command completes in an interactive terminal, the CLI may
print a one-line notice on stderr pointing to `shadowdrop update` when a newer
stable release is known. This is designed to stay out of the way:

- The release source (`api.github.com`) is contacted at most **once per 24
  hours**; results — including failed attempts — are cached in
  `$XDG_CACHE_HOME/shadowdrop` (fallback `~/.cache/shadowdrop`) on Linux/macOS
  and `%LOCALAPPDATA%\ShadowDrop\Cache` on Windows. No data beyond the
  standard HTTP request metadata is sent.
- Checks use a short timeout, are silent on any network or release-service
  failure, and never change the invoked command's exit code.
- Checks are suppressed when stdout or stderr is redirected, in CI
  environments (`CI`, `GITHUB_ACTIONS`), for `--json` invocations, for
  `--help`/`--version`, and for the `update` command itself.
- Set `SHADOWDROP_NO_UPDATE_CHECK=1` to disable automatic checks entirely;
  an explicit `shadowdrop update` still works.

## Commands

| Command                        | Purpose                                                        |
| ------------------------------ | -------------------------------------------------------------- |
| `upload [input-paths]`         | Encrypt, upload, and create a share; inputs may also come from `--files-from` or interactive selection. |
| `upload raw [input-paths]`     | Encrypt and upload only; inputs may also come from `--files-from`. |
| `share create <file-ids>`      | Create a share from previously uploaded file IDs.              |
| `share revoke <share-id>`      | Revoke a share by internal share ID.                           |
| `share cleanup`                | Delete blobs and metadata for expired and revoked shares, and reclaim unreferenced uploads. |
| `share list`                   | List bounded share lifecycle and retained-ciphertext metadata. |
| `share inspect <share-id>`     | Inspect one share and its ordered, filename-redacted file retention state. |
| `token create`                 | Create a scoped upload credential and display its token once.  |
| `token list`                   | List bounded upload-credential lifecycle metadata.             |
| `token inspect <credential-id>` | Inspect one upload credential by management ID.               |
| `token revoke <credential-id>` | Revoke one upload credential by management ID.                 |
| `queue create [share-token]`   | Write a download queue file for an existing share.             |
| `download [share-token]`       | Download and decrypt a shared file to disk (or `--queue <file>`). |
| `server status`                | Run a bounded server reachability, readiness, and compatibility preflight. |
| `update`                       | Check whether a newer stable release is available; see [Updating the CLI](#updating-the-cli). |

## Configuration

The server URL and routine upload token are resolved from three sources,
highest precedence first:

1. Command-line flags: `--server-url`, `--upload-token`
2. Environment variables: `SHADOWDROP_SERVER_URL`, `SHADOWDROP_UPLOAD_TOKEN`
3. Config file: `~/.config/shadowdrop/config.json`

```json
{
  "serverUrl": "https://drop.example.com",
  "uploadToken": "sdu1.…",
  "adminToken": "use-a-different-long-random-secret"
}
```

`uploadToken` should normally be the scoped token returned once by
`shadowdrop token create`. It authorizes `upload`, `upload raw`, and
`share create` through `/api/uploads/*` and `/api/shares`; it does not authorize
administrative routes. The bootstrap admin token is also accepted on those
scoped routes for migration and recovery.

Administrative commands (`token create/list/inspect/revoke`, `share revoke`,
`share cleanup`, and `share list`) resolve a separate token with this precedence:

1. Command-line flag: `--admin-token`
2. Environment variable: `SHADOWDROP_ADMIN_TOKEN`
3. Config-file value: `adminToken`

There is deliberately no fallback from the admin-token setting to
`--upload-token`, `SHADOWDROP_UPLOAD_TOKEN`, or `uploadToken`. Prefer protected
environment variables, secret injection, or a mode-restricted config file over
either token flag because command lines can be visible to process inspection
tools. See [Deployment Hardening](DEPLOYMENT_HARDENING.md) before exposing the
administrative boundary.

TLS trust is configured separately and is deliberately **not** read from the
config file:

- `--cacert <pem>` (or `SHADOWDROP_CACERT`) — trust an additional PEM-encoded
  anchor (self-signed server certificate or private CA). The chain is still
  validated; this is the safe option for self-signed reverse proxies.
- `-k`/`--insecure` (or `SHADOWDROP_INSECURE=1|true|yes`) — disable
  certificate validation entirely. Unsafe; see
  [Security Trade-offs](SECURITY_TRADEOFFS.md#--insecure-versus---cacert).

### Generated URLs use the CLI's server URL

`share-url` and direct-HTTP `download-url` values are built from the server
URL the CLI resolved for the invocation — the server does not inject its own
hostname. Behind a reverse proxy, configure the CLI with the public
TLS-terminated hostname (`https://drop.example.com`), not an internal address,
or the generated URLs will be unreachable for recipients.

The examples below assume:

```bash
export SHADOWDROP_SERVER_URL="https://drop.example.com"
export SHADOWDROP_UPLOAD_TOKEN="sdu1.…"
```

## Server status preflight

The public preflight needs only the server URL and never uses a configured upload or admin token implicitly:

```bash
shadowdrop server status
shadowdrop server status --json
```

Choose a more sensitive tier explicitly. The options are mutually exclusive:

```bash
shadowdrop server status --upload-authorized --upload-token "sdu1.…"
shadowdrop server status --verbose --admin-token "$SHADOWDROP_ADMIN_TOKEN"
```

`--upload-authorized` reports the selected credential's effective limits and expiry. `--verbose` reports administrative build, provider,
component, retained-storage, share-count, cleanup, and warning data. `--json` changes rendering only: endpoint selection and credential
resolution still come solely from the explicit tier option. Once `server status --json` is recognized, every outcome—including parsing,
configuration, TLS setup, connectivity, authorization, disabled capability, incompatibility, and not-ready—writes exactly one documented
JSON result to stdout. Banners and diagnostics stay on stderr.
Failure results include the selected `mode` as `public`, `upload`, or `admin`; all results include the resolved `serverUrl`, `reachable`,
`cliVersion`, nullable `protocolCompatible`, stable `outcome`, and nullable stable `error` code. Successful HTTP responses additionally
include the selected `serverStatus` projection.

| Exit code | Meaning |
|-----------|---------|
| `0` | Server is ready and protocol-compatible. |
| `1` | Usage/configuration error, explicitly selected capability is disabled, malformed response, or unexpected failure. |
| `2` | Server is reachable but not ready, including unavailable upload credential storage. |
| `3` | Connectivity or TLS transport failure. |
| `4` | Authorization failed. |
| `5` | The server operational protocol is outside the CLI-supported inclusive range `[1, 1]`. |

Human output always starts with the server URL, reachability, CLI version, protocol compatibility, and stable outcome before tier-specific
details. A `404` from an explicitly selected upload/admin status route is `capability-disabled`; a bodyless `503` while authenticating the
upload tier is `not-ready` and never includes an upload projection.

## Listing shares

Use the dedicated admin credential to list a bounded, redacted inventory:

```bash
shadowdrop share list
shadowdrop share list --status active --status cleanup-failed --page-size 50
shadowdrop share list --cursor '<next-cursor>' --page-size 200
shadowdrop share list --json
```

`--status` repeats and combines with OR. Accepted values, and their output order, are `active`, `expired`, `revoked`, `cleanup-pending`,
and `cleanup-failed`; omitting it matches all shares, while a bare `--status` carrying no value is rejected rather
than read as "all shares". `--page-size` defaults server-side to `50`, accepts `1` through `200`, and is rejected rather than clamped
outside that range. `--cursor` is the opaque continuation value from the preceding page and is bound to the normalized filters; page
size may change between requests. Pages are newest first. `totalMatching` counts the whole filter set rather than the page, and is counted
separately from it, so under concurrent lifecycle or cleanup changes it can disagree with the page it arrives with and can change between
requests.

Human output uses stable field, status, and cleanup-category ordering and always prints the total and `next-cursor` (`-` on the final page).
`--json` writes exactly the API's one protocol-v1 page value on stdout. Banners, TLS warnings, and diagnostics remain on stderr. Every
configuration, validation, HTTP, authorization, disabled-route, cursor, metadata-consistency, or unexpected-response failure returns exit
code `1`, writes a generic diagnostic to stderr, and writes nothing to stdout. The listing exposes only share ID, lifecycle timestamps and
statuses, normalized latest cleanup outcome, file count, and retained ciphertext bytes; it never exposes filenames, upload-owner or
credential identifiers, token material or hashes, blob keys, cryptographic metadata, plaintext hashes, or provider internals.

The share-list controls deliberately differ from `token list`: share listing names the size option `--page-size` and rejects values above
`200`, while upload-credential listing uses `--limit` and its API clamps values above that endpoint's maximum.

## Inspecting a share

Use the dedicated admin credential and a share's internal ID:

```bash
shadowdrop share inspect 80000000-0000-0000-0000-000000000001
shadowdrop share inspect 80000000-0000-0000-0000-000000000001 --json
shadowdrop share inspect 80000000-0000-0000-0000-000000000001 --include-filenames
```

The command prints the same lifecycle and cleanup summary as `share list`, followed by files in the share's recorded order. Each file has a
canonical lower-case UUID, retained ciphertext bytes, and one of `retained`, `deleted`, `unknown`, or `missing`. `missing` means the share
still references a file whose uploaded-file metadata row has already been reclaimed; it is reported with zero bytes instead of failing the
inspection. `--json` writes exactly one protocol-v1 inspection value on stdout. Human output uses a fixed field order and renders both
filename fields explicitly as `null` when redacted.

Filenames are sensitive. They remain `null` in human and JSON output unless `--include-filenames` is explicitly supplied; that option sends
the only filename-disclosure control accepted by the admin API. Banners, warnings, and diagnostics remain on stderr in JSON mode. The
inspection exposes no token, token hash, encryption key, credential identifier, blob key, storage path, plaintext hash, configuration, or
provider exception, and the share ID is not a download capability.

| Exit code | Meaning for `share inspect` |
|---:|---|
| `0` | The inspection completed successfully. |
| `6` | The share was not found (`404 {"reason":"not-found"}`). |
| `1` | Usage, configuration, authorization, connectivity, protocol, malformed-response, or operation failure. |

Exit code `6` is specific to `share inspect`; missing `token inspect` and `share revoke` resources continue to return `1`.

## Provisioning upload credentials

Set the dedicated admin token, then create a named credential. Names are 1 to
100 characters and, together with credential IDs, are administrative metadata
rather than secrets:

```bash
export SHADOWDROP_ADMIN_TOKEN="use-a-long-random-secret"
shadowdrop token create --name "nightly-backup" \
  --expires-in 90d --max-file-bytes 1073741824 --max-share-bytes 2147483648
# credential-id:4bd9…
# token:sdu1.…
# stderr: Store the token now: it is displayed once and cannot be recovered.
```

The token is shown only by the successful creation response. ShadowDrop never
stores plaintext upload tokens, and list/inspect cannot recover one. Move it
directly into the uploader's secret store and avoid terminal capture, shell
history, logs, support tickets, and shared configuration files.

Credential inventory and lifecycle operations are bounded and scriptable:

```bash
shadowdrop token list --limit 50
shadowdrop token list --cursor <next-cursor> --limit 50
shadowdrop token inspect <credential-id>
shadowdrop token revoke <credential-id>
```

List and inspect expose only management ID, name, timestamps, the fixed
`upload-and-share` capability, and configured byte constraints. `--json` emits
exactly one JSON value on stdout for every token command; the creation token is
inside that value, while banners, warnings, and diagnostics remain on stderr.

Revocation and expiration block every new authenticated upload/share operation
but do not delete uploaded data or revoke shares that were already created.
Each scoped credential can inspect, upload against, and share only its own
reservations/files. The bootstrap admin can use scoped routes with both legacy
ownerless and credential-owned records; a scoped credential can never claim an
ownerless or foreign record.

## Uploading and sharing

### Default upload (separate-key share)

```bash
shadowdrop upload report.pdf
# share-url:https://drop.example.com/d/qHxI_3N1cTzPNkt1WSi2rieBiSi858y-OA1Sc_OQlz4
# share-key:5f4a5a7048d41e66dd2833126184beefa46ecf4e9c3c49091a1aafb2e7acfa78
```

Send the recipient the `share-url`; deliver the `share-key` over a different
channel. Shares expire after 7 days by default; use `--expires-in` (e.g.
`--expires-in 12h`, `30m`, `14d`) to change that. Add `--download-token` to
additionally require a download bearer token, `--name`/`--display-name` to set
recipient-facing file names, and `--json` for machine-readable output. Add
`--queue-out` to also write a download queue, optionally with `--input-root` or
`--flatten` to control the destinations it records (see
[Preserving upload paths in a queue](#preserving-upload-paths-in-a-queue---input-root-and---flatten)).

### Direct-HTTP upload (no CLI needed to download)

```bash
shadowdrop upload report.pdf --direct-http
# share-url:https://drop.example.com/d/ZDYBtjkGot4OX-9sy9YaFpHsmndeMG5Ael-a9F5sygQ
# download-url:https://drop.example.com/d/ZDYBtjkGot4OX-9sy9YaFpHsmndeMG5Ael-a9F5sygQ/files/d16c25c8-…?sd-key=0%2B9Ol9…
# curl-command:curl -H 'ShadowDrop-Key: 0+9Ol9…' 'https://drop.example.com/d/…/files/d16c25c8-…' -o 'report.pdf'
```

The `download-url` works in a browser but carries the decryption key in the
`sd-key` query parameter, and the `curl-command` sends the same key in the
`ShadowDrop-Key` header. In both cases the server receives the key and decrypts
the file before streaming it, so the URL or command is as sensitive as the file
itself. Prefer the `curl-command` because it keeps the key out of URL-based
logs and browser history. Read [Security Trade-offs](SECURITY_TRADEOFFS.md)
before choosing this mode.

### Writing credentials to a file: `--secrets-out`

```bash
shadowdrop upload report.pdf --secrets-out secrets.json
# share-url:https://drop.example.com/d/8UeBnPkose2jZGWmFRbQuyET_Qj9Yvypszk5fHkBhp0
# secrets-file:/home/alice/secrets.json
```

`secrets.json` holds the `shareKey` (and `downloadBearerToken`, if one was
requested) so credentials never hit the terminal. Use `--force` to overwrite
an existing file.

### Two-step flow: `upload raw` + `share create`

```bash
shadowdrop upload raw a.bin b.bin
# file-id:…  (one per file)
# share-key:…
shadowdrop share create <file-id-1> <file-id-2> --expires-in 3d
```

### Recursive selection and input lists

Both `upload` and `upload raw` accept file and directory input paths. A directory
requires `-r`/`--recursive`; without it the command fails locally and recommends
the flag. Filters are repeatable and apply only to files discovered beneath each
directory operand:

```bash
shadowdrop upload ./project --recursive \
  --include '**/*.pdf' --include '**/*.md' \
  --exclude '**/draft-*' --exclude '**/private/**'
```

Patterns match the complete `/`-separated path relative to the directory operand.
`*` matches within one path segment, `?` matches one character within a segment,
and a complete `**` segment matches zero or more segments. Thus `**/*.pdf` matches
both `report.pdf` and `docs/report.pdf`. Use `\*`, `\?`, or `\\` for literal
wildcard or backslash characters. Repeated includes are ORed, repeated excludes
are ORed, and exclusion wins. With no include, all discovered regular files are
initially selected. Matching is case-sensitive except on Windows.

Discovery includes dotfiles and hidden directories and does not consult
`.gitignore` or other ignore files. It does not traverse directory symlinks or
reparse-point directories. Discovered file symlinks are followed only when their
final target remains inside the physical directory root; links outside that root,
dangling links, and links that cannot be resolved are skipped, counted as
excluded, and named on standard error. The same selection and diagnostics apply
to `--dry-run`, including JSON mode, whose standard output remains one result
object. The directory-link check is path-based, so it cannot survive a directory
being swapped for a link mid-traversal by a local attacker with write access to
the tree (see
[Security Trade-offs](SECURITY_TRADEOFFS.md#separate-key-mode-default)). Explicit
file operands—including file symlinks—retain normal explicit-file behavior and
bypass include/exclude filters. Recursively discovered files are rechecked
against the root immediately before encryption, which narrows but does not
eliminate a link-swap race. Files within each directory are ordered by normalized
relative path; command-line operands come first, followed by `--files-from`
sources in the order those options appear.
Overlapping roots and repeated records fail the existing duplicate-file check.

Use repeatable `--files-from <file|->` to read one path per record from a strict
UTF-8 list. Empty records are ignored; all other whitespace is part of the path,
and there is no comment, quote, escape, or environment-variable syntax. Relative
positional and listed paths resolve against the directory in which the command
started. `--files-from -` reads standard input, may appear once, and cannot be
combined with `--interactive`:

```bash
find ./exports -type f -print | shadowdrop upload --files-from -
shadowdrop upload raw --files-from nightly-inputs.txt
```

### Previewing uploads with `--dry-run`

Add `--dry-run` to either upload command to resolve and validate the complete
local plan without reading server configuration, constructing a TLS/HTTP client,
contacting the server or release source, or creating/overwriting output files:

```bash
shadowdrop upload ./project -r -i '**/*.pdf' \
  --queue-out project.queue.json --input-root ./project --dry-run
shadowdrop upload raw --files-from nightly-inputs.txt --dry-run --json
```

The plain result lists each absolute source path, plaintext and encrypted sizes,
the queue destination when applicable, selected/excluded counts and byte totals,
intended queue/secrets paths, and every unchecked server-side validation. JSON
mode emits exactly one object with `status`, `files`, `totals`, `intendedOutputs`,
`uncheckedValidations`, and `errors`; locally invalid plans use `status: "invalid"`,
expose no partial file or output plan, and exit non-zero.

Dry-run checks recursive selection, glob and list validity, duplicates, readable
non-empty files, encrypted sizes, display names, share/direct-HTTP combinations,
queue destinations, and prospective output paths. It deliberately cannot check
server availability, authentication, upload capabilities, account quota, or the
server's file-size limit. `--force` is validated as permission to overwrite but
never causes an overwrite. `--dry-run` is deterministic and cannot be combined
with `--interactive`.

### Upload size limits and batch behavior

Before any file content is sent, `upload` and `upload raw` fetch the effective
encrypted-file limit: the smaller of the server's limit derived from
`Upload:MaxBytes` and the credential's optional `--max-file-bytes`. The client
validates the whole batch, while the server separately enforces both that file
limit and the whole multipart-body limit. A credential's optional
`--max-share-bytes` caps the sum of immutable encrypted lengths in each share;
omitting it means no aggregate-share cap. Request-count and consumable
byte-budget quotas are not implemented.

If any selected file would exceed the effective limit, the command reports
every oversized file with its computed upload size and the maximum, uploads
nothing, and exits non-zero. Resolving the limit is mandatory: against a server
that does not expose it, every upload fails before transfer. If an upload fails
mid-batch, remaining files are not attempted and the command exits non-zero.

### Retrying an interrupted upload

Automatic retries after a transport failure or inactivity timeout reuse the
same reserved file ID. While cleanup is pending or the server retains the
claim because a write or cleanup may have succeeded only in part, a retry
with that ID returns HTTP 400 before another blob is written. The CLI stops
retrying on that response. Run the upload again to obtain a fresh reservation.
Keep the previous file ID for the operator to [investigate separately](DEPLOYMENT.md#investigating-interrupted-deletes-and-uncertain-uploads).
A lost response can also mean the original upload completed.

## Downloading

### Separate-key download

The recipient passes the share URL (or bare share token plus `--server-url`)
and the key. The decrypted file is written to `./<original-filename>`:

```bash
shadowdrop download "https://drop.example.com/d/qHxI_…" \
  --share-key 5f4a5a7048d41e66dd2833126184beefa46ecf4e9c3c49091a1aafb2e7acfa78
# writes ./report.pdf
```

Use `--out` to choose the destination:

```bash
# explicit file path (parent directories are created as needed)
shadowdrop download "https://drop.example.com/d/qHxI_…" --share-key 5f4a… --out incoming/renamed.pdf

# directory destination — an existing directory, or any value ending in a separator
shadowdrop download "https://drop.example.com/d/qHxI_…" --share-key 5f4a… --out incoming/
# writes ./incoming/report.pdf
```

A value that neither ends in a separator nor names an existing directory is
taken as a file path. Absolute paths and `..` segments in `--out` are honored
as written; the share's announced filename, by contrast, is reduced to a safe
leaf name and can never introduce directories of its own.

If the destination file already exists and matches the shared file, the command
reports it as already downloaded and exits zero; if it exists but differs, the
command fails and leaves the file untouched. Interrupted downloads resume from
the `.shadowdrop-partial` file left next to the destination.

`--share-key-file <path>` reads the key from a file instead. If the share
holds multiple files, pick one with `--file <file-id>` — or use a queue to
download all of them to disk. If the share was created with
`--download-token`, the recipient must also pass `--bearer-token <token>`
(this value is only ever taken from the command line).

### Download output streams

The decorated startup banner is written once to **stderr** before executable command work begins; use
`--no-banner` to suppress it. Download progress, `START`/`SUCCESS` lines, and the final `SUMMARY` are written
to **stdout**, for both single-file and queue downloads and in both plain-text
and rich terminal modes. Errors, per-item `FAILED` lines, interactive prompts,
and the guided download summary also go to **stderr**.

> **Breaking change:** download progress and status output moved from stderr to
> stdout. Scripts that captured stderr to read progress, or that relied on
> stdout carrying the decrypted bytes, must be updated. `download` no longer
> writes file content to stdout at all — use the default output path or `--out`.

### Download queues (multi-file, resumable)

A queue is a JSON file describing every file in a share and where to put it.
Create one at upload time with `--queue-out`, or later:

```bash
shadowdrop queue create "https://drop.example.com/d/8UeBnPkose…" --out queue.json
```

By default the queue is **secret-free** — the recipient supplies the key:

```bash
shadowdrop download --queue queue.json \
  --share-key 7510130e70eedda83f0e98ac1350380e322a69654fb1651febce755a6af37bdc \
  --output-root incoming
```

Files land under `--output-root` (default: the current directory) at each
entry's effective destination, creating directories as needed. Interrupted
downloads resume where they left off.

With `--embed-secrets` (on `upload`, or on `queue create`) the credentials are
embedded in the queue file itself, making it self-contained — and as sensitive
as the files it references:

```bash
shadowdrop queue create "https://drop.example.com/d/8UeBnPkose…" \
  --embed-secrets --out queue.json
shadowdrop download --queue queue.json --output-root incoming
```

### Preserving upload paths in a queue: `--input-root` and `--flatten`

`upload --queue-out` preserves each file's path **relative to the directory the
command ran in**, so the recipient's download reproduces your layout:

```bash
cd ~/project
shadowdrop upload --queue-out ~/my.queue file1 sub/file3 docs/*
# queue destinations: file1, sub/file3, docs/doc1, …
```

Use `--input-root <directory>` when the files live under a different root; a
relative value is resolved against the current directory:

```bash
shadowdrop upload --queue-out ~/my.queue --input-root ~/project ~/project/sub/file3
# queue destination: sub/file3
```

A selected file **outside the effective root is rejected before anything is
uploaded**, naming the file. Use `--flatten` for files collected from unrelated
locations — it derives no source root at all and keeps only each leaf name:

```bash
shadowdrop upload --queue-out ~/my.queue --flatten ~/a/report.pdf /tmp/notes.txt
# queue destinations: report.pdf, notes.txt
```

Both options require `--queue-out` and cannot be combined. Every destination is
computed and validated *before* the first byte is uploaded, so the command fails
without creating a share when a path component cannot be sanitized into a usable
name, when the same file is selected more than once, or when one destination
would have to be both a file and another entry's directory. Everything else is
normalized rather than rejected: characters that are not portable become `_`,
and two files whose destinations would otherwise be identical get a
deterministic ` (2)`, ` (3)`, … suffix. `--name` and
`--display-name` replace the destination's leaf while keeping its directory;
under `--flatten` the display name simply is the destination.

`queue create` for an existing share still produces flat destinations, because
the original uploader paths are not part of the share.

### Queue file format (version 2)

```json
{
  "shadowDrop": "1.0",
  "queueVersion": "2.0",
  "serverUrl": "https://drop.example.com/",
  "shareToken": "8UeBnPkose…",
  "files": [
    { "fileId": "…", "fileName": "file1", "length": 100 },
    { "fileId": "…", "fileName": "file3", "length": 300, "outputPath": "sub/file3" }
  ]
}
```

| Field | Required | Meaning |
| --- | --- | --- |
| `shadowDrop` | yes | Product marker version, currently `1.0`. |
| `queueVersion` | yes | Queue format version, currently `2.0`. |
| `serverUrl` | yes | Absolute HTTP or HTTPS base URL of the server hosting the share, without user information, query string, or fragment. |
| `shareToken` | yes | Public share token. One queue describes exactly one share. |
| `credentials` | no | Embedded `shareKey` and optional `downloadBearerToken` (see `--embed-secrets`). |
| `files` | yes | Non-empty list of files from the queue's share. |
| `files[].fileId` | yes | File identifier within the share. |
| `files[].fileName` | yes | Server-announced file name. When `outputPath` is omitted, this is also the destination and must be one portable path segment; with a safe explicit `outputPath`, it may contain separators. |
| `files[].length` | yes | Plaintext size in bytes; zero or greater. |
| `files[].outputPath` | no | Destination relative to `--output-root`. Omitted when it equals `fileName`. |
| `files[].plaintextSha256` | no | Lowercase hex SHA-256 of the plaintext, verified after decryption. |

Destinations are portable and validated on read: `/` is the only directory
separator, and absolute, drive-qualified, UNC, `.`/`..`, and empty-segment paths
are rejected, as are segments ending in a dot or a space and segments named
after a Windows reserved device (`CON`, `NUL`, `LPT1`, …). Two entries are
rejected when they collide case-insensitively or when one would have to be both
a file and another's directory. Downloading also reserves
`<destination>.shadowdrop-partial` and `<destination>.shadowdrop-partial.json`
next to every destination for resume state, so a queue whose entries claim those
paths is rejected as well.

> **Breaking change (pre-v1):** version 1 queues placed `serverUrl` and
> `shareToken` on every file entry and required `outputPath`. They are rejected
> rather than migrated — the CLI tells you to recreate the queue with
> `shadowdrop queue create` or `shadowdrop upload --queue-out`. Queue files are
> short-lived, so recreating one is cheaper than carrying a legacy reader.

## Share administration

```bash
shadowdrop share revoke <share-id>   # revoke immediately
shadowdrop share cleanup             # delete blobs and metadata of expired/revoked shares
```

Both commands require the dedicated admin-token configuration described above;
they never use the upload token.

`share cleanup` prints one `share-cleanup:` line mirroring the API response
field for field:

```text
share-cleanup:candidates-scanned=2 shares-completed=1 blobs-deleted=3 blobs-already-missing=4 failures=5 sweep-candidates-inspected=6 sweep-uploads-deleted=7 sweep-blobs-already-missing=8 sweep-failures=9 skipped=false
```

The `sweep-*` fields report the same run's reclamation of completed uploads that
no share references, which the server governs with
`ShadowDrop:Cleanup:UnreferencedUploadRetention`. `failures` is the run total and
already includes `sweep-failures`. `skipped=true` means another run held the
cleanup lease and nothing was attempted.

The internal share ID is reported as `shareId` in the `--json` output of
`upload` and `share create` — capture it at creation time if you may need to
revoke the share later.

## Pre-v1 route migration

Scoped uploads are a deliberate pre-v1 breaking change. Routine clients now
use `GET /api/uploads/capabilities`, `POST /api/uploads/reservations`,
`POST /api/uploads`, `GET /api/uploads/{fileId}`, and `POST /api/shares`.
The former upload/share-creation operations under `/api/admin/uploads` and
`POST /api/admin/shares` were removed without compatibility aliases. Update
direct API scripts to the scoped routes, provision an upload credential, keep
the existing `--upload-token`/`SHADOWDROP_UPLOAD_TOKEN`/`uploadToken` setting
for it, and move administrative scripts to the new admin-token setting.
