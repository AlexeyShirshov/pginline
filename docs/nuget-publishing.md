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

## Automatic milestone releases

Create a branch named `release/<milestone>`, for example `release/0.1.1`, and merge its pull request into main. The release workflow checks that the PR came from this repository, was merged, targets main, and matches an existing milestone. Descriptive legacy branch names such as `release/0.1.0-foundation` are also accepted.

1. `release-milestone.yml` creates an annotated tag `v0.1.1` on the exact merge commit. The annotation contains the milestone description, PR and issue references, current issue states and a changelog. It also records the exact milestone issue membership and PR identity in a machine-readable annotation trailer. It does not mark issues complete at tag creation.
2. It explicitly dispatches `publish-nuget.yml` with the tag as the ref. A tag written with the built-in GITHUB_TOKEN does not fire the ordinary push event. The dispatch preserves the existing NuGet Trusted Publishing policy and the tag-restricted `nuget` environment.
3. The publishing workflow builds and tests the tagged commit and packs version `0.1.1`. The `package` job must pass the native integration smoke, parity evidence check, automation tests and package metadata validation.
4. The separate `close-milestone` job, which requires successful `package`, marks the open issues recorded in the release tag as completed. After verifying all recorded work is closed, it closes the matching milestone. It never closes work for ordinary PR/branch CI or manual tags without automation metadata. If issue membership changed since tagging or another PR remains open in the milestone, it fails rather than closing unrelated work. Existing closed issues retain their state reasons. This job is idempotent and can be retried after a partial API failure.
5. The publish job requires the build/test/pack and closure jobs, checks release readiness and uses the existing NuGet OIDC login. Successful build/test completion closes the development milestone even if publishing later fails or is blocked by #21; the tag remains unchanged.
6. Only after a successful publish job does it create a GitHub Release using the human-readable annotation (without its metadata trailer).

Tags are immutable in this automation. A retry reuses an existing annotated tag on the same commit, never replaces one that points elsewhere, and dispatches publication again. Run **Release milestone** manually on main with the number of the already merged release PR to retry. The tagged commit must contain a working publish workflow. Older commits do not acquire later workflow changes: backfilling an old PR can dispatch its old workflow, but cannot bypass its packaging gate or add later milestone closure/finalization steps. Do not retag an old milestone to a different commit; use a new version if the tagged code must change.

### Optional AI-generated release notes

No model or API key is required. With no key, the annotation uses the milestone description, PR description and exact issue list. To enable AI summaries, create a restricted [OpenRouter API key](https://openrouter.ai/keys) and add it as the repository Actions secret `OPENROUTER_API_KEY`. The repository variable `RELEASE_NOTES_MODEL` selects the model; the default is `openrouter/free` (free model router, subject to availability/rate limits). Choose an explicitly free model if avoiding charges is essential; other model IDs may be billable.

The model receives bounded, publicly available metadata from the merged PR, milestone issues, commits and changed-file patches. Large patches may be incomplete. Do not enable this external service for confidential changes or include credentials in commit messages or code. The key is used only by the tag-preparation step, never by NuGet publishing. No tools, shell commands, runner secrets or write permissions are exposed to the model. The response is constrained to short text bullets and labeled as AI-generated. Issue status, closure scope, commit, version, tag and publication decisions remain deterministic; the model cannot supply or modify the machine-readable issue snapshot. Missing keys, rate limits, invalid model responses or request errors fall back to the PR description without blocking release preparation. The annotation is generated once and preserved on retry.

## Workflow

[.github/workflows/publish-nuget.yml](../.github/workflows/publish-nuget.yml)

Pull requests run the Linux x64 PostgreSQL source-build smoke in `native-smoke.yml`, and independently pack the managed project, validate metadata and upload a CI artifact in the NuGet workflow. Manual runs on ordinary branches and release-tag runs independently execute the native source-build baseline before packing. They cannot publish. A tag of the form `vX.Y.Z` (optionally with a prerelease suffix) uses the version without the initial v. A manual run on an existing release tag can also publish.

The publish job downloads the exact package produced by the package job, checks its release payload, and only then requests temporary NuGet credentials via `NuGet/login`. Only the publish job has `id-token: write`. The external actions are pinned to commit SHAs.

## Current release gate

The PoC uses a preinitialized cluster and a development-only native runtime location. **It is not ready for public NuGet distribution.** Issue [#21](https://github.com/AlexeyShirshov/pginline/issues/21) tracks native asset/resource packaging, runtime resolution, redistribution notices and clean-consumer testing.

The release check requires the Linux x64 native library and `THIRD-PARTY-NOTICES.txt` in the package as a minimum safeguard against publishing a managed-only artifact. When #21 is implemented, expand this check to cover the chosen package layout, required platform/runtime resources, and clean-consumer smoke tests. The minimum check alone does not establish package readiness or platform support.

PgInline's own code is MIT. PostgreSQL and other dependencies retain their respective licenses; do not redistribute their binaries before their license and notice requirements have been addressed.

After the release packaging is complete and verified, merging a release branch triggers the automatic flow above. Manual tag pushes are also supported, for example:

```sh
git switch main
git pull --ff-only
git tag v0.1.0-alpha.1
git push origin v0.1.0-alpha.1
```

This example does not reserve a version or publish a package by itself.
