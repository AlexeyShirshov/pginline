# PostgreSQL 17.5 reference fixture

`pg17.expected.jsonl` is the stock PostgreSQL result `reference.jsonl` from [the successful #74 candidate run](https://github.com/AlexeyShirshov/pginline/actions/runs/48380095692), [Linux x64 AOT job](https://github.com/AlexeyShirshov/pginline/actions/runs/48380095692/job/148586068517), artifact 16324213967. The captured image digest is `postgres@sha256:fbcea1bd13b6a882cd6caa6b58db3ae5c102efe50ec625b3e2a5cbc50db5bfe4`. The job independently compared all 17 named rows with PgInline.

The Linux x64 AOT CI job must reproduce the snapshot using that exact stock image, with no published ports or external network. Every installed RID and execution mode independently executes the same SQL fixture and compares its actual output to this reference. A change to the expected results must be justified by an intentional fixture/engine-version change and a fresh verified stock run; do not bless a mismatch by copying PgInline output.

This is deterministic SQL semantics coverage, not Nextorm integration or exhaustive SQL parity.
