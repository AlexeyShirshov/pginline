# NuGet publishing

PgInline uses [NuGet Trusted Publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing) with GitHub Actions OIDC. No long-lived NuGet API key is required.

## One-time setup

1. On nuget.org, open your account's **Trusted Publishing** page and add a GitHub policy:
   - Repository owner: `AlexeyShirshov`
   - Repository: `pginline`
   - Workflow file: `publish-nuget.yml` (file name only)
   - Environment: `nuget`
   - Owner: the NuGet user or organization that will own PgInline.
   - Scope the package glob to `PgInline`; allow publishing new packages and new versions as applicable.
2. In GitHub, create the `nuget` environment (Settings → Environments). Restrict deployments to release tags matching `v*`; configure required reviewers if desired. Set the environment's `NUGET_USER` secret to your **NuGet profile username**, not an email address. A repository-level secret with the same name also works.
3. Ensure release tag creation and changes are restricted to trusted maintainers. The workflow also rejects tags whose commit is not reachable from main.

## Workflow

[.github/workflows/publish-nuget.yml](../.github/workflows/publish-nuget.yml)

Pull requests run the Linux x64 PostgreSQL source-build smoke in `native-smoke.yml`, and independently pack the managed project, validate metadata and upload a CI artifact in the NuGet workflow. Manual runs on ordinary branches and release-tag runs independently execute the native source-build baseline before packing. They cannot publish. A tag of the form `vX.Y.Z` (optionally with a prerelease suffix) uses the version without the initial v. A manual run on an existing release tag can also publish.

The publish job downloads the exact package produced by the package job, checks its release payload, and only then requests temporary NuGet credentials via `NuGet/login`. Only the publish job has `id-token: write`. The external actions are pinned to commit SHAs.

## Current release gate

The PoC uses a preinitialized cluster and a development-only native runtime location. **It is not ready for public NuGet distribution.** Issue [#21](https://github.com/AlexeyShirshov/pginline/issues/21) tracks native asset/resource packaging, runtime resolution, redistribution notices and clean-consumer testing.

The release check requires the Linux x64 native library and `THIRD-PARTY-NOTICES.txt` in the package as a minimum safeguard against publishing a managed-only artifact. When #21 is implemented, expand this check to cover the chosen package layout, required platform/runtime resources, and clean-consumer smoke tests. The minimum check alone does not establish package readiness or platform support.

PgInline's own code is MIT. PostgreSQL and other dependencies retain their respective licenses; do not redistribute their binaries before their license and notice requirements have been addressed.

After the release packaging is complete and verified, merge the workflow to main, configure the policy and environment, and create a release tag, for example:

```sh
git switch main
git pull --ff-only
git tag v0.1.0-alpha.1
git push origin v0.1.0-alpha.1
```

This example does not reserve a version or publish a package by itself.
