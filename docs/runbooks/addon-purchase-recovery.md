# Marketplace add-on purchase integrity — review before rollout

This change is an unvalidated draft. Do not merge or deploy until the focused PostgreSQL and Stripe adapter tests pass, and the financial reconciliation process is accepted.

## State and invariants

- A per-org session advisory lock coordinates purchases with checkout, subscription/invoice webhooks and per-property usage sync.
- A journal row is committed before the Stripe mutation. The subscription update uses a single request for all changed items, metadata and a per-operation idempotency key.
- The journal is removed in the same transaction that persists the selected and paid add-ons. A lost commit response must never trigger an unconditional Stripe rollback.
- A failed purchase is compensated only when Stripe's current marker, customer, status, invoice, period and items match the intended applied state.
- The recovery job checks unresolved operations every five minutes. It does not replay an ambiguous apply: unchanged remote state is not proof that an in-flight call failed. Independent changes, renewal, or an unexpected invoice require operator review.
- A verified recurring-item rollback sets Restored=true, but **does not resolve the financial incident**. Unresolved rows block new purchases, checkouts and per-property updates. The previous entitlements remain governed by the stored paid add-ons and subscription status.

## Operator review (not automated; do not run against production during development)

1. Identify journal Id and OrgId, subscription, prior item IDs, quantities, original metadata and proration timestamp. Verify tenant ownership.
2. In a read-only review of Stripe's subscription, invoice and pending invoice items, establish whether the apply or compensation actually completed. Check renewal, discounts, taxes, proration credit/debit and final invoices. Same proration timestamp is helpful, not a financial guarantee.
3. For an ambiguous apply with no marker, establish that no mutation is in flight before clearing the incident. Never automatically replay a failed purchase.
4. Escalate a finalized invoice or differing proration amount for authorized billing correction (credit note/refund if appropriate). Do not delete an unrelated item or overwrite a portal update.
5. Under the same org advisory lock, an authorized operator may mark ResolvedAt only after confirming subscription state and net billing are correct. Preserve the journal for audit and delayed webhook protection.

## Remaining verification

- Run dotnet test --filter "FullyQualifiedName~OrgAddonServiceTests|FullyQualifiedName~StripeWebhookSubscriptionStateTests|FullyQualifiedName~CommercialAddons2026PostgresTests|FullyQualifiedName~BillingCheckoutPostgresTests".
- Run the full CI build, architecture tests and formatting gates.
- Execute the added Stripe.net 50.1.0 adapter mock-client tests (single POST, item identity, compensation, portal conflict, incomplete snapshot). Also test actual form serialization and invalid second price against an isolated HTTP handler. Verify no real Stripe credentials are available to tests.
- Execute the added lost-commit-response, cancellation, delayed/duplicate webhook and portal-conflict tests; extend to a portal change between read and update. Stripe does not expose a compare-and-swap subscription update; the read-before-write narrows but cannot eliminate an external race.
- Confirm the billing review workflow and financial equivalence of compensation in Stripe test mode or an offline simulator before enabling the feature. An unresolved incident intentionally blocks purchases instead of risking another charge.
