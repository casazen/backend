# Backend end-to-end checks

The onboarding examples cover two Playwright scenarios.

- [L2](onboarding-plg.spec.ts) intercepts onboarding requests and uses the frontend demo helpers.
- [L3](l3/onboarding-plg-l3.spec.ts) uses the real API. It skips unless `E2E_LOCAL` or `E2E_STAGING` is set.

The [Golden Journey workflow](../.github/workflows/e2e-golden-journey.yml) builds `Casazen.Web` in Release and runs `bash e2e/stack/ci-run.sh` from the separate [frontend checkout](https://github.com/casazen/frontend). It selects the matching frontend branch when available and falls back to the base branch. Changes to these backend examples alone do not update the suite run by CI.

[CasaZen project documentation](../docs/README.md)
