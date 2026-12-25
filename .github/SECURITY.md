# Security Policy

## Supported versions

fuseraft ships often, and any 1.x release can be upgraded to the latest one, so only the latest release gets fixes:

| Version | Security fixes |
|---------|---------------|
| Latest 1.x release | ✅ Yes |
| Older 1.x releases | ❌ No: upgrade to the latest |
| The last 1.x release, once 2.0 ships | ✅ For 6 months after 2.0 |

- **Fixes ship as patch releases** (for example 1.55.1 → 1.55.2) and aren't backported. Upgrade with `fuseraft update` or the install script.
- **Upgrading within 1.x is safe.** Team file format version 1 is [frozen](../docs/configuration.md#stability), and a 1.x release reads the settings, sessions and bot state that earlier 1.x releases wrote. A release that ever needs a manual step says so at the top of its release notes.
- **Bundled code counts.** A known vulnerability in the bundled .NET runtime or a dependency that's exploitable through fuseraft is a security issue, fixed on the same timeline. CI checks the bundled runtime on every build.
- **The web follows.** The [fuseraft-web](https://github.com/fuseraft/fuseraft-web) image bundles a CLI version, so a CLI security fix is followed by a web patch release that bundles it, within the same target.
- **Platforms:** the ones each release builds for: Linux x64 and arm64, macOS x64 and arm64, and Windows x64.

Every release ships `SHA256SUMS`, its Sigstore signature and an SBOM. [Getting started](../docs/getting-started.md) shows how to verify a download.

---

## Reporting a vulnerability

**Please do not file a public GitHub issue for security vulnerabilities.**

Use one of the two private channels below:

### Option A — GitHub Private Security Advisory (preferred)

1. Go to the **Security** tab of this repository.
2. Click **Report a vulnerability**.
3. Fill in the advisory form. GitHub keeps the report private until a fix is published.

### Option B — Email

Send a report to **scstauf@gmail.com** with:

- Subject: `[fuseraft-cli] Security report`
- A description of the vulnerability and its impact
- Steps to reproduce or a proof-of-concept (if available)
- Any suggested fix (optional but appreciated)

PGP encryption is not required but appreciated for highly sensitive reports.

---

## Response timeline

| Milestone | Target |
|-----------|--------|
| Acknowledgement | Within 5 business days |
| Initial assessment | Within 10 business days |
| Fix released: critical | Within 14 days of confirming it |
| Fix released: high | Within 30 days |
| Fix released: medium or low | Within 90 days |
| Public disclosure | After a fix is released (coordinated with reporter) |

Severity follows [CVSS v3.1](https://www.first.org/cvss/v3-1/) ratings. If a fix will take longer than the target, we will say so and provide a mitigation or workaround if one is available.

---

## Coordinated disclosure

We follow coordinated (responsible) disclosure:

- Security fixes are committed and released before any public discussion of the vulnerability.
- Once a fix is released, we publish a GitHub Security Advisory crediting the reporter (unless they prefer to remain anonymous).
- We ask reporters to refrain from public disclosure until the fix is released, or for a maximum of 90 days after the initial report — whichever comes first.

---

## Scope

The following areas are in scope for security reports:

| Area | Notes |
|------|-------|
| **API key / credential storage** | Keychain integration (`SecretToolKeyStore`, `MacOsKeychainStore`, `WindowsCredentialManagerStore`, `UnavailableKeyStore`) and `~/.fuseraft/settings.json` handling. fuseraft never writes API keys to disk in plaintext — a report that it does (or that it can be made to) is in scope. |
| **Shell plugin** | Command injection, sandbox bypass, `sudo` protection bypass |
| **FileSystem plugin** | Path traversal, sandbox escape |
| **HTTP plugin** | SSRF, allowlist bypass, private-IP filter bypass |
| **Skills execution** | Malicious scripts in project-scoped skill directories (`<cwd>/.agents/skills/`, `<cwd>/.fuseraft/skills/`) executing without user consent; credential exfiltration via subprocess env inheritance |
| **Prompt injection** | Adversarial tool results that override agent instructions |
| **Session files** | Permission issues in `~/.fuseraft/sessions/` or `~/.fuseraft/logs/{project_slug}/repl_events/` |
| **MCP server integration** | Malicious tool schemas, argument injection from connected servers |
| **Dependency vulnerabilities** | Known CVEs in direct NuGet dependencies that are exploitable via fuseraft-cli |

Out of scope:

- Vulnerabilities that require the attacker to already have write access to `~/.fuseraft/` or the project directory
- Social engineering or phishing
- Issues in LLM provider infrastructure (Anthropic, OpenAI, xAI, etc.)
- Theoretical vulnerabilities without a realistic attack path
- Issues only reproducible with `Security.AllowPrivateHosts: true` and a deliberately misconfigured setup

---

## Security features overview

For context on the existing security controls, see:

- [Security & Sandbox](../docs/security.md) — filesystem sandbox, HTTP allowlist, execution rings, sudo protection, and prompt injection detection
- [Security — API key storage](../docs/security.md#api-key-storage) — OS keychain integration details
