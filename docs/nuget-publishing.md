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

1. `release-milestone.yml` resolves the actual merged PR, existing milestone and exact merge commit. Its read-only build/test job checks out that commit, builds the native engine, runs the PostgreSQL integration smoke and validates the parity evidence. Where present, the release-automation unit tests also run.
2. Only after that verification succeeds, the write-enabled release job creates an annotated tag `v0.1.1` on the verified merge commit. The annotation contains the milestone description, PR and issue references, current issue states and optional AI-generated notes. A machine-readable trailer records exact issue membership and PR identity.
3. It closes the recorded open issues as completed, verifies there is no remaining open work, and closes the milestone. If issue membership changed since tagging or another PR remains open in the milestone, the job fails rather than closing unrelated work. Existing closed issues retain their state reasons.
4. It creates a GitHub source release from the annotated tag (without its metadata trailer). No NuGet publication is needed for this step. A deterministic Installation and upgrade section includes a version-specific NuGet link, the .NET CLI command to add or update the package, and Visual Studio Package Manager Console install/update commands. These instructions use the exact tag version and explicitly apply only once that package version is published; the source release does not certify package availability.
5. The separate `dispatch-publish` job explicitly dispatches `publish-nuget.yml` on the tag. A tag written with the built-in GITHUB_TOKEN does not fire the ordinary push event. The dispatch preserves the existing NuGet Trusted Publishing policy and tag-restricted `nuget` environment.
6. The publishing workflow independently builds and tests the tagged commit, packs the milestone version, checks package readiness and publishes via OIDC. A dispatch failure, a NuGet failure or the current native-package gate (#21) cannot undo the GitHub release, tag or milestone completion.

Tags are immutable in this automation. A retry reuses an existing annotated tag on the same commit, never replaces one that points elsewhere, and retries the remaining work. Run **Release milestone** manually on main with the number of the already merged release PR to retry or backfill. The current automation is checked out from main, while build/test runs against the original merge commit. This permits historical source releases without changing their code. The tagged commit's own publishing workflow still applies to NuGet and cannot bypass its packaging gate. Do not retag an old milestone to a different commit; use a new version if the tagged code must change.

### Optional AI-generated release notes

No model or API key is required. With no key, the annotation uses the milestone description, PR description and exact issue list. To enable AI summaries, create a restricted [OpenRouter API key](https://openrouter.ai/keys) and add it as the repository Actions secret `OPENROUTER_API_KEY`. The repository variable `RELEASE_NOTES_MODEL` selects the model; the default is `openrouter/free` (free model router, subject to availability/rate limits). Choose an explicitly free model if avoiding charges is essential; other model IDs may be billable.

Optionally enable OpenCode Console as a second, free-model fallback. Create a Console API key at [OpenCode](https://opencode.ai/) and add it as the Actions secret `OPENCODE_API_KEY`. The optional repository variable `OPENCODE_RELEASE_NOTES_MODEL` defaults to `opencode/deepseek-v4.1-flash-free`. Free models are restricted to the official OpenCode client; direct API calls from third-party clients receive HTTP 403 (see [Inference API](https://opencode.ai/docs/console/api/inference)). Accordingly, the script downloads the official Linux x64 OpenCode CLI v2.4.5 only when needed, verifies its pinned SHA-256, and uses the supported non-interactive `opencode run --standalone --format json` command with an explicit free model. Free models are temporary and can have regional/account/usage restrictions. No paid OpenCode model is selected as a fallback; a missing key, unavailable model, CLI error or invalid output moves to the next provider. The CLI runs outside the repository with isolated HOME/XDG directories, denied tool permissions and policies, and only its own provider key in the subprocess environment. No attempt is made to bypass Console restrictions.

Optionally enable Hugging Face Inference Providers as a fallback (or as the only provider if the OpenRouter key is absent): create a fine-grained Hugging Face access token with Inference Providers permission and add the repository Actions secret `HF_TOKEN`. Set `HF_RELEASE_NOTES_MODEL` if needed; its default is `Qwen/Qwen3-Coder-Next:cheapest`. This service can consume paid credits; configure it only if you accept that billing. It is not guaranteed to be free or an independent routing backend. The provider order is OpenRouter, OpenCode CLI, Hugging Face, then deterministic PR notes. The two HTTP API providers use their respective fixed HTTPS endpoints. Logs distinguish GitHub evidence preparation, HTTP status, and fixed local validation failures, without printing provider response bodies, prompts, or credentials.

The model receives bounded, publicly available metadata from the merged PR, milestone issues, commits and changed-file patches. Large patches may be incomplete. Do not enable this external service for confidential changes or include credentials in commit messages or code. Provider credentials are used only by the optional read-only generate-notes job, never by NuGet publishing or the write-enabled tag/release job. The OpenCode model is denied tool actions and the CLI receives neither GitHub credentials nor other providers' secrets. Only validated, bounded text (base64-encoded JSON) crosses into the write-enabled release job, where it is validated again; the latter never invokes a provider. No runner write permission is exposed to models. Failure of the optional notes job does not block a release whose build and tests succeeded. The response is constrained to short text bullets and labeled as AI-generated. Issue status, closure scope, commit, version, tag and publication decisions remain deterministic; the model cannot supply or modify the machine-readable issue snapshot. Missing keys, rate limits, invalid model responses or request errors fall back to the PR description without blocking release preparation. The annotation is generated once and preserved on retry.

## Workflow

[.github/workflows/publish-nuget.yml](../.github/workflows/publish-nuget.yml)

Pull requests and main pushes run the Linux x64 PostgreSQL source-build smoke in `native-smoke.yml` only when native/managed code, build inputs, tests, parity inventory or the smoke workflow change. Unrelated documentation and release automation changes retain a lightweight successful check and skip native compilation; manual dispatch or an unavailable diff runs full verification. Pull requests independently pack the managed project, validate metadata and upload a CI artifact in the NuGet workflow. Manual runs on ordinary branches and release-tag runs independently execute the native source-build baseline before packing. They cannot publish. A tag of the form `vX.Y.Z` (optionally with a prerelease suffix) uses the version without the initial v. A manual run on an existing release tag can also publish. Manual tag pushes or direct publishing runs do not close issues or create GitHub releases; use the milestone workflow for that.

The `release-readiness` job downloads the exact package produced by the `package` job and checks its release payload. It has no deployment environment or OIDC permission. The `publish` job depends on successful `release-readiness`, downloads the same immutable artifact, and only then enters the `nuget` environment and requests temporary NuGet credentials via `NuGet/login`. A package rejected by the readiness gate fails validation and skips publishing without creating a NuGet deployment. Only the publish job has `id-token: write`. The external actions are pinned to commit SHAs. Existing deployment history is not changed, and historical tags retain their original workflow.

## Current release gate

The PoC uses a preinitialized cluster and a development-only native runtime location. **It is not ready for public NuGet distribution.** Issue [#21](https://github.com/AlexeyShirshov/pginline/issues/21) tracks native asset/resource packaging, runtime resolution, redistribution notices and clean-consumer testing.

The release check requires the Linux x64 native library and `THIRD-PARTY-NOTICES.txt` in the package as a minimum safeguard against publishing a managed-only artifact. When #21 is implemented, expand this check to cover the chosen package layout, required platform/runtime resources, and clean-consumer smoke tests. The minimum check alone does not establish package readiness or platform support.

PgInline's own code is MIT. PostgreSQL and other dependencies retain their respective licenses; do not redistribute their binaries before their license and notice requirements have been addressed.

Merging a release branch triggers the automatic GitHub source release after verification regardless of NuGet readiness. After release packaging is complete and verified, the independent publishing workflow can also be run by pushing a manual tag, for example:

```sh
git switch main
git pull --ff-only
git tag v0.1.0-alpha.1
git push origin v0.1.0-alpha.1
```

This example does not reserve a version or publish a package by itself.
