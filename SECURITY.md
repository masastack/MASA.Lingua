# Security Policy

[简体中文](SECURITY.zh-CN.md)

## Supported versions

| Version | Supported |
|---|---|
| 1.3.x | yes |
| < 1.3 | no |

## Reporting a vulnerability

Please do **not** report security vulnerabilities through public GitHub issues.

Instead, report them privately via [GitHub Security Advisories](https://github.com/masastack/MASA.Lingua/security/advisories/new) ("Report a vulnerability"). Include as much of the following as you can:

- Type of issue (e.g. injection, authentication bypass, information disclosure)
- Affected component (server distribution endpoints, admin UI, SDKs, CLI)
- Step-by-step reproduction or proof of concept
- Impact assessment

We aim to acknowledge reports within 5 business days and will keep you informed of the fix progress.

## Security model notes

The platform's documented access model (anonymous read endpoints, separately controlled write endpoints, SSO-only admin UI — see [docs/deployment.md](docs/deployment.md#access-model)) is a design decision for trusted networks, not a vulnerability; reports about it should go through regular issues first.
