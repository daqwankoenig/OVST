# Contributing to OVST

Thank you for your interest in OVST. The project aims to assist volunteer and nonprofit inspectors with local-first, human-led drone roof inspection. OVST is Windows-first and under active development; it is not a finished or production-ready inspection product.

## Ways to contribute

Bug fixes, tests, documentation, accessibility improvements, technical reviews, proposals, and feature ideas are welcome. Before significant work, check existing issues and pull requests and discuss behavior-changing proposals where practical. This helps avoid duplicated work and gives maintainers a chance to confirm direction before implementation.

## Product direction and technical decisions

Product & Specification owns product behavior, MVP scope, lifecycle rules, privacy and data expectations, reporting behavior, safety positioning, and other Product requirements. Development owns technical implementation decisions that do not change Product behavior.

Contributors may propose changes, but an issue, pull request, or implementation does not itself establish or change OVST Product requirements. A change to Product behavior or scope requires appropriate Product & Specification approval. A bug fix that restores already-approved behavior does not require a new Product decision just because a contributor found the bug.

Maintainers may decline, defer, or request changes to a technically sound contribution when needed to preserve product direction, scope, safety, privacy, or project priorities.

## Development

Install the .NET 10 SDK, then run these commands from the repository root:

```powershell
dotnet build .\OVST.slnx
dotnet test .\OVST.slnx
```

Add or update focused tests when behavior changes, and update documentation when it is affected. See [DEVELOPMENT.md](docs/DEVELOPMENT.md) for repository workflow notes.

## Protect inspection data and licensing

Do not contribute real or private inspection photographs, inspection records, property/location data, credentials, secrets, signing material, databases, or backups. Do not add assets, models, or datasets unless their provenance and redistribution rights are established and documented.

## Community and security reporting

OVST has adopted the Contributor Covenant Code of Conduct; see CODE_OF_CONDUCT.md. Report Code of Conduct concerns privately to help@ovst.on.spiceworks.com rather than through public issues or discussions.

GitHub Private Vulnerability Reporting is the approved mechanism for sensitive security reports. Do not post sensitive vulnerability details in ordinary public issues or discussions. The repository readiness process must verify that Private Vulnerability Reporting is enabled and usable before public launch; see the public repository readiness report.