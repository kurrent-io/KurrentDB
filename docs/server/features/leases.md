---
title: Leases
order: 8
---

# Leases

A lease is a named, time-limited lock that the cluster stores. Clients use it to choose a single active
owner from a group of competing processes: at most one owner holds the lease at a time, and when the
owner stops renewing it, another process can take it over.

Leases are provided by the [Kontrol Plane](../configuration/kontrol-plane.md). They are available only
when the Kontrol Plane is enabled. Otherwise, every request fails with `LEASES_ERROR_LEASES_NOT_SUPPORTED`.

::: warning
The leases API is unstable and can change in future releases.
:::

## API

Leases are managed through gRPC with `LeasesService`. See the
[API definition](https://github.com/kurrent-io/KurrentDB/blob/master/proto/kurrentdb/protocol/v2/leases/leases.proto)
for the full description of every operation and the
[error details](https://github.com/kurrent-io/KurrentDB/blob/master/proto/kurrentdb/protocol/v2/leases/errors.proto).

| Operation        | Description                                                                          | Permissions             |
|:-----------------|:-------------------------------------------------------------------------------------|:------------------------|
| `Create`         | Creates a released lease with the specified time-to-live and initial metadata.        | Admin or Operations     |
| `Delete`         | Deletes the lease regardless of its owner, optionally only the specified incarnation. | Admin or Operations     |
| `Acquire`        | Acquires the lease if it's released, expired, or already held by the same owner.       | Any authenticated user  |
| `Renew`          | Extends the lease held by the owner for another time-to-live period.                  | Any authenticated user  |
| `UpdateMetadata` | Replaces the metadata of the lease held by the owner.                                 | Any authenticated user  |
| `Release`        | Releases the lease held by the owner, so another owner can acquire it immediately.     | Any authenticated user  |

A lease must be created before it can be acquired. Usually, it's created once, when the application is deployed.

### Incarnation

`Create` returns the incarnation of the lease. The incarnation never changes while the lease exists, and a lease that
is deleted and created again with the same name gets a new one. Only `Delete` accepts it: the owners refer to the lease
by its name, and the fencing token already distinguishes the ownership epochs of different incarnations.

Pass the incarnation to `Delete` to delete that incarnation only. Otherwise, `Delete` isn't safe to repeat: if the first
attempt succeeds but its response is lost, and the lease is created again in the meantime, the repeated request deletes
the new lease, together with its owner and metadata. With the incarnation, the repeated request fails with
`LEASES_ERROR_LEASE_NOT_FOUND` instead.

### Owners

Every request that acts on behalf of an owner carries the owner identifier, which must be a UUID. Each process
that competes for the lease must use its own identifier. The identifier is not tied to the user that sends
the request.

### Time-to-live

The time-to-live is set when the lease is created. The owner must renew the lease before the time-to-live elapses.
Otherwise, the lease expires and another owner can acquire it.

`Acquire` and `Renew` return the remaining time of the lease. The owner must measure it from the moment
it sent the request, not from the moment it received the response, so the owner always considers the lease expired
no later than the server does. Renew the lease well before the remaining time elapses, for example after a third of it.

The minimum time-to-live is 700 ms with the default settings, and it depends on the
[Kontrol Plane timeouts](../configuration/kontrol-plane.md#leases). `Create` rejects a smaller value with
`SERVER_ERROR_BAD_REQUEST`, and the error message states the minimum.

### Fencing token

Every acquisition and every release increments the fencing token of the lease, so the token identifies
the ownership epoch. The renewal and the metadata update don't change it. The token never decreases, even if the lease
is deleted and re-created.

This guarantee holds within the lifetime of the Kontrol Plane state only. Turning the Kontrol Plane off and on again
starts a fresh Kontrol Plane (see [Storage](../configuration/kontrol-plane.md#storage)), and the tokens start again,
so they can be lower than, or equal to, the tokens issued before. If the resources protected by the lease remember
the tokens, reset them as follows:

1. Stop every lease owner, or otherwise make sure none of them can reach the protected resources. Restarting
   the database nodes isn't enough: the owners are client processes, and an owner that acquired the lease before
   the reset keeps its token. If the resource accepted that token after the reset, it would reject the lower tokens
   of the new owners.
2. Wait until the resources have processed or discarded every request that the owners sent before they were stopped,
   such as a request still in transit or queued, for the same reason. Then reset the tokens remembered by the resources.
3. Create the leases again, then start the owners, so they acquire the leases and get new tokens before they write.

`UpdateMetadata` and `Release` require the token returned by `Acquire`, and they act on that ownership epoch only.
So a delayed or repeated `Release` can't release the lease that the same owner has acquired again since then.
If the response to `Release` is lost, repeat the request. It fails with `LEASES_ERROR_LEASE_NOT_HELD` if the first attempt
succeeded, and either way the owner no longer holds the lease.

The owner passes the token returned by `Acquire` to the resources protected by the lease. A resource that remembers
the highest token it has seen can reject the requests of a previous owner, which might still be running because it hasn't
noticed that its lease has expired.

### Metadata

A lease carries metadata: an arbitrary binary value that the client encodes in any format. `Acquire` returns
the metadata to the new owner, and the owner replaces it with `UpdateMetadata`. The update requires the fencing
token returned by `Acquire`, so it fails if the lease has been taken over since then, even by the same owner.
The release keeps the metadata, so the next owner receives the value written by the previous one.

The metadata also has a revision, which orders the updates made within the same ownership epoch. `Acquire` returns
the current revision. `UpdateMetadata` requires the expected revision, succeeds only if it matches the current one,
and returns the new revision, which the owner passes to its next update. A stale update, such as a delayed attempt of
a request that the owner has already given up on, carries an outdated revision, so it can't overwrite a newer one.

If the outcome of an update is unknown, for example because the request timed out or was canceled, repeat the same
update, with the same metadata and the same expected revision, before making the next one. The repeated update succeeds
and returns the new revision whether or not the original attempt was applied. Don't send updates for the same lease
concurrently: only one of them can succeed, and the others fail with `LEASES_ERROR_LEASE_NOT_HELD`.

Keep the metadata small. The metadata, together with the rest of the request, must fit in a single gRPC message,
which is limited to 4 MiB.

## Scalability

Only the operations that change the state of the lease are written to the Kontrol Plane's Raft log: creation,
deletion, acquisition, release, and the metadata update. The renewal, which is the most frequent operation,
is not. The Kontrol Plane leader tracks renewals in memory and confirms them with the regular Raft heartbeats,
so concurrent renewals share the same confirmation round, and they don't cause any disk writes.

As a result, the number of leases is limited by how often their owners acquire them and update their metadata,
rather than by how often they renew them. A cluster can serve hundreds of leases that are renewed every few seconds.

Because the renewals are tracked in memory, a new Kontrol Plane leader doesn't know when each lease was last renewed.
It restarts the time-to-live of every held lease instead. This never shortens a lease, but a lease whose owner has
stopped can take up to one more time-to-live period to become available after a Kontrol Plane leader change.

## Example: fault-tolerant catch-up subscriptions

A catch-up subscription processes events in order, from a position that the client chooses. Running it in
a single process makes the processing a single point of failure, but running it in several processes at once
processes every event several times. A lease solves this: several instances of the application compete for
the lease, and only the owner runs the subscription. The lease metadata stores the checkpoint, the position of
the last processed event, so the next owner resumes where the previous one stopped.

The checkpoint is a stream revision when you subscribe to a stream, or a log position when you subscribe to `$all`.
The checkpoint format is up to the application, for example a 64-bit integer, or a pair of integers for a log position.

Create the lease once, with empty metadata and a time-to-live of several seconds, for example `orders-processor`.
Then, every instance of the application runs this loop:

1. Generate an owner identifier when the instance starts.
2. Call `Acquire`. If it fails with `LEASES_ERROR_LEASE_UNAVAILABLE`, another instance holds the lease: wait
   and try again later.
3. Read the checkpoint from the returned metadata, and remember the returned fencing token and metadata revision.
   If the metadata is empty, the subscription has never run, so start it from the beginning.
4. Start the catch-up subscription from the position after the checkpoint.
5. While the subscription runs:
   - Call `Renew` periodically, well before the remaining time elapses.
   - After processing a batch of events, or at a regular interval, call `UpdateMetadata` with the
     position of the last processed event, the fencing token from step 3, and the metadata revision returned
     by the previous update (or by `Acquire` for the first one). If the call times out, repeat it with the same
     checkpoint and revision before saving the next checkpoint. Every update is written to the Kontrol Plane's
     Raft log, so don't save the checkpoint after every event.
6. If `Renew` or `UpdateMetadata` fails with `LEASES_ERROR_LEASE_NOT_HELD`, or the remaining time
   elapses before a renewal succeeds, stop the subscription immediately and go back to step 2.
   Another instance can already be processing the events.
7. When the instance shuts down, stop the subscription, save the final checkpoint with `UpdateMetadata`,
   and call `Release` with the fencing token from step 3. Another instance can then take over immediately, without waiting for the
   time-to-live to elapse.

The fencing token and the metadata revision make the checkpoint safe: a previous owner that hasn't yet noticed it lost
the lease can't overwrite the checkpoint, because its `UpdateMetadata` call carries an outdated token, and a delayed
attempt of an earlier update from the current owner can't move the checkpoint back, because it carries an outdated revision.

The events processed after the last saved checkpoint are processed again by the next owner, so the processing
is at-least-once. The event handlers must be idempotent, or they must skip the events that have already been processed.
For example, a handler can store the position of the event (the stream revision or the log position) together with
its result in the target system, in the same transaction, and skip any event whose position is not greater than
the stored one.

The fencing token doesn't detect such repeated events, because the next owner processes them with its own valid token.
It protects only from a previous owner: pass the token to the systems the handlers write to, so they can reject
the writes of an owner that has lost the lease but is still running.
