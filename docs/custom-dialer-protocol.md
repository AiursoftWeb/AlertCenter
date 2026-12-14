# Custom Dialer Service Protocol

AlertCenter supports placing voice call alerts through any custom dialer service
that implements the standardized WebSocket gateway protocol on `/ws/voice-dialer`.

This protocol is independent of the dialer backend implementation: a dialer client
may be backed by a SIP/VoIP gateway, a PBX bridge, a dedicated hardware gateway, or
any other telephony worker capable of maintaining an outbound WebSocket connection.

## Server Configuration

Enable the custom dialer provider in `Voice` configuration (typically via
environment variables):

```ini
Voice__Provider=CustomDialer
Voice__CustomDialer__Token=<shared-bearer-token>
Voice__CustomDialer__DispatchTimeoutSeconds=90
Voice__CustomDialer__PlayTimes=3
Voice__CustomDialer__RingTimeoutSeconds=45
```

Optional audio clip key mapping per incident notification event (defaults shown):

```ini
Voice__CustomDialer__Clips__NewIncident=new_incident
Voice__CustomDialer__Clips__Escalated=escalated
Voice__CustomDialer__Clips__Reopened=reopened
```

Validation bounds:

- `Voice:CustomDialer:Token`: required, non-empty secret shared with dialer clients.
- `Voice:CustomDialer:DispatchTimeoutSeconds`: `5`–`600` (default `90`).
- `Voice:CustomDialer:PlayTimes`: `1`–`5` (default `3`).
- `Voice:CustomDialer:RingTimeoutSeconds`: `10`–`120` (default `45`).

When `Voice:Provider` is `TencentCloud` (the default) or `Voice:CustomDialer:Token`
is empty, `/ws/voice-dialer` returns `503 Service Unavailable`.

## Connection and Authentication

- **Endpoint**: `wss://<host>/ws/voice-dialer` (`ws://` for local development only).
- **Required header**: `Authorization: Bearer <token>` (verified in constant time;
  invalid or missing tokens receive `401 Unauthorized`).
- **Optional header**: `X-Client-Id: <clientId>`.
- **Handshake timeout**: After the WebSocket upgrade succeeds, the client must send
  a valid `hello` JSON frame within 15 seconds or the server closes the connection.
- **Message size limit**: 256 KB per UTF-8 text frame.

## Message Format

All messages are UTF-8 JSON objects containing a lowercase `type` discriminator.
Unknown properties are ignored for forward compatibility.

### Client -> Server

#### 1. `hello`

Sent immediately after connecting and optionally re-sent whenever capabilities or
available audio clips change.

```json
{
  "type": "hello",
  "protocolVersion": 1,
  "clientId": "dialer-01",
  "clientVersion": "1.0.0",
  "capabilities": ["dial", "clip"],
  "clips": ["new_incident", "escalated", "reopened"],
  "ts": 1733750000000
}
```

- `protocolVersion` (optional integer, defaults to `1`): Protocol revision spoken by
  the client.
- `clientId` (required string): Unique identifier for this dialer client instance.
- `clientVersion` (optional string): Client software version for diagnostics.
- `capabilities` (optional string array): Supported feature tags (for example
  `"dial"`, `"clip"`, or future extensions). Clients advertising capabilities must
  include `"dial"` to be selected for outbound calls; omitting `capabilities` is
  treated as dial-capable.
- `clips` (optional string array): Pre-installed audio clip keys available on this
  client. When dispatching, AlertCenter prefers an online client that reports the
  requested clip key and falls back to any online dial-capable client.
- `ts` (optional integer): Unix timestamp in milliseconds.

#### 2. `pong`

Heartbeat reply to a server `ping` (updates last-seen timestamp).

```json
{
  "type": "pong",
  "ts": 1733750000000
}
```

#### 3. `call_status`

Lifecycle progress and terminal outcome for a dispatched `dial` command.

```json
{
  "type": "call_status",
  "commandId": "cmd-uuid",
  "status": "completed",
  "outcome": "accepted",
  "httpStatus": 200,
  "reason": "Played 'new_incident' (3x)",
  "durationSec": 14,
  "ts": 1733750014000
}
```

- `commandId` (required string): Echoes the `commandId` from `dial`.
- `status` (required string):
  - Intermediate: `dialing`, `answered` (informational; does not complete dispatch).
  - Terminal: `completed`, `no_answer`, `rejected`, `failed`, `cancelled`.
- `outcome` (terminal states):
  - `accepted`: The recipient answered and the prompt completed successfully.
  - `rejected`: Explicit pre-dial rejection (invalid number, policy/allowlist block,
    missing clip, rate limit, busy/concurrency conflict, or no online dialer client).
    AlertCenter marks the recipient as retryable by an administrator.
  - `unknown` (or omitted): The call may already have been placed (no answer, mid-call
    failure, disconnect, or dispatch timeout). AlertCenter records the outcome as
    unknown and never auto-retries to avoid duplicate calls.
- `httpStatus` (optional integer): Standardized HTTP-like status code describing the
  terminal result (`200`, `400`, `403`, `404`, `408`, `409`, `429`, `499`, `500`, `503`).
- `reason` (optional string): Human-readable diagnostic summary.
- `durationSec` (optional integer): Connected call duration in seconds.

### Server -> Client

#### 1. `dial`

Requests an outbound voice call playing the named audio clip.

```json
{
  "type": "dial",
  "commandId": "cmd-uuid",
  "phoneNumber": "+8613800138000",
  "clip": "new_incident",
  "playTimes": 3,
  "ringTimeoutSec": 45
}
```

#### 2. `cancel`

Requests cancellation of a queued or in-progress `dial` command.

```json
{
  "type": "cancel",
  "commandId": "cmd-uuid"
}
```

#### 3. `ping`

Application-level keepalive probe; client replies with `pong` echoing `ts`.

```json
{
  "type": "ping",
  "ts": 1733750000000
}
```
