# VibeMeter.Agent — configuration and freshness

`VibeMeter.Agent` is the headless sibling of the WPF app: every interval it
collects usage from every provider, maps the reports onto the collection API's
snapshot contract, and POSTs them — queueing snapshots for later whenever the
API is unreachable. A cycle is not the same thing as a row: the publish policy
below decides which cycles are worth writing.

## Configuration (environment variables)

| Variable | Required | Default | Meaning |
|----------|----------|---------|---------|
| `VIBEMETER_API_BASE_URL` | yes | — | Collection API root, e.g. `https://api.example.com`. Absolute http(s) only. |
| `VIBEMETER_AGENT_TOKEN` | yes | — | Bearer token for the collection API. Read fresh for every publish; never logged or written to disk. |
| `VIBEMETER_AGENT_INTERVAL_SECONDS` | no | `300` | Seconds between publish cycles. Minimum 10. |
| `VIBEMETER_AGENT_STALENESS_MINUTES` | no | `20` | How old a provider's **underlying data** may be before the agent omits it from the snapshot. Minimum 1. See below. |
| `VIBEMETER_ACCOUNT_LABEL` | no | — | Account label published with each provider (`^[a-z][a-z0-9-]{0,31}$`). Unset sends no account fields. See the README's "Account labels". |
| `VIBEMETER_ACCOUNT_LABEL_OVERRIDES` | no | — | Per-provider labels, e.g. `codex=shared,google=personal`. |
| `VIBEMETER_CLAUDE_ACCOUNTS` | no | — | Several Claude Code folders on this machine, each published as its own account: `folder=label` entries separated by commas, semicolons or newlines, e.g. `~/.claude=webcoda,~/.claude_personal=personal`. Unset reads the one default folder exactly as before. See below. |

Invalid values fail fast at startup with one aggregated message naming every
problem — except an invalid account label or Claude folder entry, which is
ignored with a logged warning so a typo never stops publishing.

## Several Claude accounts on one machine

Claude Code keeps one sign-in per configuration folder: `~/.claude` by default,
or whatever `CLAUDE_CONFIG_DIR` names. Someone who runs a work sign-in in
`~/.claude` and a personal one in `~/.claude_personal` has two Claude accounts
on one machine, and `VIBEMETER_CLAUDE_ACCOUNTS` makes the agent read and
publish both:

```
VIBEMETER_CLAUDE_ACCOUNTS=~/.claude=webcoda,~/.claude_personal=personal
```

- **Unset (the default) changes nothing.** One Claude provider reads the
  default folder (`CLAUDE_CONFIG_DIR`, else `~/.claude`) and publishes under
  `VIBEMETER_ACCOUNT_LABEL`, as before. One small difference with a label set:
  a failed or not-signed-in Claude reading now carries the account key of the
  last account seen, so the API files it under that account rather than a
  separate label-only entry.
- **Set, the list replaces the default folder entirely** — `CLAUDE_CONFIG_DIR`
  is ignored for Claude. Include `~/.claude` in the list if it is one of the
  accounts. One Claude provider per entry, in list order; each publishes under
  its own label, and the machine label is not used for Claude.
- **Each entry is `folder=label`**, split on the last `=`. A leading `~` and
  `$VAR`/`${VAR}`/`%VAR%` are expanded. Labels follow the account-label rule
  (`^[a-z][a-z0-9-]{0,31}$`). An invalid entry, a folder listed twice or a
  label used twice is skipped with a warning at startup (the first wins); a
  list with nothing usable falls back to the default folder and says so.
- **Use the same label for the same account on every machine.** The server
  keys each account by its account key (derived from the Claude organisation
  and account, never from the folder), and the label is how the companion app
  names it — two machines calling one account by different names make the
  newest name win.
- **One document per further account.** The API requires unique provider ids
  per snapshot, so the first folder's reading rides in the usual document and
  each further folder's in a document of its own, all with the same
  `observedAt`. The publish policy decides once per cycle over all of them;
  each document has its own idempotency key and queue entry. If the API is
  unreachable or refuses the token, the remaining documents are queued at once
  rather than each waiting out the same failure. The cycle reports the worst
  outcome (`--once` exits non-zero if any document was queued or refused).
- **Removing a folder does not retract its account.** The server never deletes
  an account a document stops mentioning, so the removed folder's last reading
  stays on the server until it ages out.
- **Every log line names the account**, e.g. `Provider 'claude' (personal)
  omitted: …`, and the startup line lists `claude (webcoda), claude
  (personal), …`. `--dry-run` prints every document and summarises each
  account on its own line.
- The usage endpoint rate-limits by IP address, so a 429 for one folder pauses
  the live reading for every folder; a rejected sign-in in one folder does not
  affect the others.

## Freshness gating (why a provider can be missing from a snapshot)

**The trap.** The collection API composes each provider's latest view by
taking, per `providerId`, the **first occurrence across snapshots ordered
newest-first by `observedAt`** — and `observedAt` is the *publish* time, not
the time the data was observed. Some providers are read from local files that
only refresh while the corresponding CLI runs on *that* machine — Claude reads
`~/.claude/usage_cache.json` (or the desktop app's
`plan-usage-history.json`). An idle machine can hold a days-old Claude reading
yet stamp its snapshot `observedAt=now`, win the merge, and mask the fresh
reading from the machine actually being used.

**Why omission, not `state="stale"`.** The merge is time-ordered and ignores
the state field, so a stale-but-newer entry still masks a fresh-but-older one.
The only correct fix is for the agent to say nothing about that provider for
the cycle; the other machine's fresh reading then wins.

**How freshness is derived, per provider:**

- **File-derived (Claude)** — the source's own observation time: the timestamp
  inside the CLI's `usage_cache.json`, the latest sample in the desktop
  history, or the file's last-write time when neither is present.
- **Fetched live over HTTP each cycle (Codex usage API, Z.ai)** — inherently
  current; never omitted for staleness.
- **Cannot be determined** — the report is **kept** (an inability to measure
  age must never silently erase data) and a note logged once per provider.

**Behaviour:**

- A successful (`Ok`) report whose underlying data is older than the threshold
  is **omitted** and the omission logged with its age and reason. "Older" is
  strict: an observation exactly at the threshold is still fresh.
- If **every** provider would be omitted, the cycle is skipped entirely — the
  API requires 1..16 providers, and an empty document would be a guaranteed
  400.
- `not-configured`, `disabled`, and `error` reports keep their existing
  behaviour; gating only concerns data that is present but stale.

## Publish policy (why a cycle can write no row)

Collecting is cheap; a row in a DTU-constrained shared database is not. A host
that refreshes for the sake of its own UI — the tray app defaults to every 60
seconds — would otherwise write about **1,440 near-identical rows per user per
day**. `VibeMeter.Publishing.PublishPolicy` decides, per cycle, whether the
snapshot is worth sending:

- **Content fingerprint.** A SHA-256 over the *mapped document with
  `observedAt` excluded*, used only to answer "has anything actually changed".
  It is never sent anywhere. The `Idempotency-Key` header is unchanged — it
  still hashes the exact bytes, `observedAt` included, because a key that
  ignored the timestamp would let two genuinely different documents collide on
  one key and the API answers `CONFLICT` to a repeated key with a different
  body.
- **Minimum interval (4 min 50 s).** Never publish more often than this, *even
  when the figures changed* — otherwise a provider whose percentage ticks every
  cycle hands the cap straight back. Nothing is lost: the newer figures go out
  on the first cycle after it elapses. Worst case ≈ 298 rows per day.
- **Heartbeat (23 minutes).** Publish anyway when nothing has changed for this
  long. Without it the stored `observedAt` decays into "when the numbers last
  moved", and a machine that is switched off becomes indistinguishable from one
  whose quota simply has not budged. Idle floor ≈ 62 rows per day.
- **One startup publish (desktop host only).** The tray app may spend a single
  publish on having started, so a relaunch is not silent for up to a heartbeat.
  It is granted *below* the minimum interval, never above it: a host that starts
  inside the floor waits for the floor rather than buying a row, and the
  allowance is spent the first time anything is published. The agent does not
  get one — it is restarted by service managers and supervisors, and a crash
  loop must not become a write loop.

The decision is a pure function of (previous fingerprint, last publish time,
current fingerprint, now, startup publish unspent), so it can be read and
tested on its own. The two values it remembers live in a single
`publish-policy.state` file inside the host's offline-queue directory — the one
path the publishing library is already given — so a service restart, a
supervisor restarting a crash loop, a scheduled `--once`, or the tray app
rebuilding its publish host when its settings are saved does not publish afresh
each time. Losing that file costs one extra row, never data.

Both hosts persist that state. The tray app originally kept it in memory, on
the reasoning that a relaunch is a person and one row is cheap — but its host is
rebuilt at startup *and on every saved setting*, so each rebuild read back
"nothing published yet" and published regardless of the floor. Observed in
production as four rows inside five minutes against a 290-second minimum. The
startup publish above is that requirement done as a bounded rule instead.

`--once` treats a policy skip as success (exit `0`): the run did its job and
concluded the server already knows.

## Deployment

For building (`dotnet publish`), running unattended — systemd on Linux,
a Scheduled Task on Windows — the environment variable reference, and
troubleshooting, see [agent-deployment.md](agent-deployment.md).
