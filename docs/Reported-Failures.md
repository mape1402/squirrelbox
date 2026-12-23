# Reported failures and retry ownership

An operation can fail while its external failure handling succeeds. The local
exception protocol `Exception.Data["SquirrelBox.Inbox.ReportedFailure.v1"]` holds
a nonblank external retry owner; its `InnerException` holds the business error.
Set this only after the external reporting/durable-enqueue contract succeeds.
It is not derived from message headers, reply metadata or caller-supplied text.

`InboxFailure.FromException` retains the original business details and owner.
Pigeon persists Failed and the retained reply snapshot before acknowledging this
handled delivery. It does not mark business work Completed. Ordinary errors still
throw; unreported deferred errors retain Mule's existing retry policy. Mule skips
an already persisted reported failure, preventing replay of its business work.

InMemory and EF stores retain reported failed entries for their idempotency
window, including Forever locks. Expiration can permit reopening. Payload
conflicts remain conflicts; ordinary failed entries still reopen under existing
behavior. The default policy resolves reported failed duplicates as Replay.
Pigeon exposes their retained result through the existing completion-metadata
envelope, preserving compatibility with replay observers. A custom policy resolver
must preserve this ownership contract. An intentional new business attempt needs
a new execution/idempotency key; reusing a key means replaying its original result.

Deploy the matching core, storage, Pigeon and Mule packages together. Old adapters
do not implement this protocol. No schema migration is required: ownership is
stored in the existing failure-details JSON. Roll back the matched cohort; retain
failure evidence and decide explicitly whether an ownership marker may be cleared.
Publication and inbox persistence are not a distributed transaction. A persistence
error after reporting remains an error and may cause at-least-once redelivery;
callback deduplication and a durable outbox remain relevant to that crash window.

Tests cover original-error capture, invalid signals, duplicate policy, replacement
contexts, inline/deferred delivery, Mule retry ownership, expiry/Forever/conflicts,
and EF row serialization across fresh contexts. The EF test uses the EF InMemory
provider and does not prove SQL Server locking/crash behavior. Integration with
the matched Krackend source is tested by its versioned FailureCohort test project.
