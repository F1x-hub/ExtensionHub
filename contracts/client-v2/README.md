# The client and the hub: one conversation, replayed twice

`scenario.json` is a conversation over protocol v2: requests in order, what each
answer must contain, and the events between them (a folder is connected, a
release is published, the executor replaces the folder, time passes, a hub
release is published).

It is replayed in two places:

- `tests/Hub.Tests/ClientContract.cs` sends the requests to the hub itself, in
  the sandbox of the hub tests;
- `client/test/contract.test.ts` sends them to `client/test/fake-hub.ts`, the fake
  hub every other client test runs on.

So the fake hub cannot drift from the hub where the scenario reaches. The same
client test also runs the client through an update, an abandoned update and a
hub update, and fails if the client sends a request (an action with a set of
fields) the scenario has no step for.

`shapes.json` holds the field names of every answer, top level and nested
objects, recorded from the hub. Both replays compare with it, so the fake hub
answers with the same fields as the hub, no more and no fewer.

## Format

A step with a request:

```json
{ "name": "bind with the proof",
  "request": { "action": "bind", "proof": "<folder proof>" },
  "answer": { "ok": true, "bindingVerified": true },
  "absent": ["proofFile"] }
```

- `name` is unique; `shapes.json` is keyed by it.
- `request` is sent with `protocolVersion`, `productId` and a `requestId` added;
  a field of the same name in the step wins (this is how a request for another
  product is sent).
- `<folder proof>` is the nonce from the last `proofFile` an answer named;
  `<confirm proof>` is the nonce from the last `operation.confirmProofFile`. Both
  are read from the folder at the moment the answer names the file, as the client
  does.
- `answer` lists what must be there; fields it does not name are free here and
  pinned by `shapes.json`. `<string>`, `<number>` and `<proof file>` stand for any
  value of that kind.
- `absent` lists dotted paths that must not be in the answer.

An event: `{ "event": "connect", "version": "0.2.0" }`, `publish` (a product
release of `version`), `executor` (the queued update replaces the folder),
`clock` (`hours` pass), `publishHub` (a hub feed; without `version` it names the
running hub).

## Changing the protocol

1. Change the hub and the scenario; run the hub tests.
2. Record the field names again:

   ```
   set HUB_CONTRACT_RECORD=<repository>\contracts\client-v2\shapes.json
   dotnet run --project tests/Hub.Tests/Hub.Tests.csproj --configuration Release
   ```

   Read the diff of `shapes.json`: it is the change of the protocol as a client
   sees it.
3. Run `npm test` in `client/` and bring the fake hub and the client in line.

## What the scenario does not reach

The hub window's actions (rollback, skipped version), `RECOVERY_REQUIRED` and
`CLEANUP_PENDING`, a feed that needs a newer hub, a stale feed with a cached copy,
a locked product, foreign state of a hub 1.x. The fake hub models them from
`src/Hub/Protocol/V2.cs` by reading; the hub's own tests cover the hub side.
