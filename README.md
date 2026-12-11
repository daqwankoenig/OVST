# OVST

OVST is a free, open-source, local-first desktop application in development to assist volunteer and nonprofit drone roof inspections. It is Windows-first at this stage.

## Status

OVST is under active development. It is not a finished or production-ready inspection product, and a complete desktop workflow is not yet available.

The current foundation includes domain and lifecycle rules, local SQLite persistence, recovery-oriented file operations, backup and restore logic, and automated tests. The Application, Desktop, Reporting, and Automated Review projects are not complete user-facing features. No Automated Review model or dataset has been selected.

## Intended Windows MVP

The MVP is intended to help inspectors organize inspections, import and review drone photographs, record findings, and produce inspection reports. Optional Automated Review may help prioritize photographs for human attention. These are goals, not a claim that the features are already implemented.

## Human-led inspection and safety

OVST is intended to assist visual inspection of elevated roof areas; it does not replace the human inspector. Automated Review is optional and cannot certify a roof or an Inspection. The human inspector remains responsible for inspection decisions.

One goal is to reduce unnecessary physical access to roofs. OVST does not guarantee defect detection, certify that a roof is safe, or establish that physical roof access is safe.

## Local-first direction

Core operation is intended to work without an OVST account, subscription, OVST cloud service, or required Internet connection. This describes the product direction, not a verified security or privacy guarantee for every current or future feature.

## License

OVST-owned source code is licensed under [GNU GPLv3](LICENSE). Third-party components and assets remain subject to their respective licenses and redistribution terms; this does not relicense them under GPLv3. See [dependency and licensing notes](docs/DEPENDENCIES.md).

## Contributing

Contributions are welcome; see [CONTRIBUTING.md](CONTRIBUTING.md). An issue, pull request, or accepted implementation does not independently establish OVST Product requirements.
