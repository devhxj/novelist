# Novelist workspace

Follow [AGENTS.md](AGENTS.md) for repository rules. Before a feature or refactor, read the [architecture index](docs/architecture/README.md) and [acceptance gates](docs/architecture/05-development-roadmap-and-acceptance-gates.md).

- Run .NET commands from the repository root. See [build and test](docs/build-setup.md) and [NativeAOT packaging](docs/releases/release-process.md).
- Keep the AwAUI desktop composition root in `Novelist.App`, contracts in `Novelist.Contracts`, interfaces in `Novelist.Core`, storage and runtime services in `Novelist.Infrastructure`, and MAF adapters in `Novelist.Agent`. See [module boundaries](docs/architecture/02-module-architecture-and-boundaries.md).
- Use the host approval coordinator for file edits and preserve baseline checks. Deleting a record always requires confirmation. Keep path, network, migration and sandbox protections intact. See [storage and event contracts](docs/architecture/04-data-contracts-and-engineering-standards.md).
- For corpus, retrieval or database changes, run the [required benchmarks](docs/corpus-driven-writing/development-plan.md). Use offline model and external-process doubles in tests.
- Keep credentials, model weights, runtime binaries, user data and local logs out of source control.
