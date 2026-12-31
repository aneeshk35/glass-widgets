# Glass Link protocol, v2

How Glass Widgets on two computers (Mac or Windows, any mix) find each other, pair, and exchange
clipboard items, files and system status over the local network. Nothing goes through a server.

v2 replaces v1. Compared with v1 it adds a commitment step to pairing (so a man in the middle can't
search for matching codes), limits on unauthenticated connections, and stricter rules for which
device a connection belongs to. A v2 device closes any connection whose first frame is a v1 hello.

Words in **MUST** are requirements both implementations follow. Both live in this repository:
Swift in `Sources/GlassWidgets/Link/`, C# in `windows/GlassLink.Core/`.

## Discovery

Every device broadcasts a UDP beacon to port **47813** every 5 seconds, to the broadcast address of
each active IPv4 interface:

```json
{"gw": 2, "id": "<device uuid>", "name": "Sam's MacBook Pro", "os": "mac", "port": 47812}
```

Beacons are **unauthenticated hints**. Receivers:

* MUST ignore their own `id` and beacons whose `gw` isn't 2.
* MUST keep at most **32** nearby entries in total and at most **2** distinct ids per source IP.
  When full, beacons with new ids are dropped. Entries expire 20 s after their last beacon.
* MUST NOT let a beacon from a different IP change the host of an existing nearby entry before that
  entry expires. The first source keeps the entry, so a flood of spoofed beacons can't redirect a
  Pair click.
* MUST NOT store a beacon's host or port in a paired device's record. Only an authenticated
  connection updates the record (see Connections).
* SHOULD publish nearby-list changes to the UI at most about once a second.

A device can also be reached by typing its address (`192.168.1.20` or `host:port`).

## Transport and framing

TCP, port **47812** by default. Every frame is a 4-byte big-endian length followed by that many bytes.

| Limit | Value |
| --- | --- |
| Max frame before the connection is ready (hello, commit, pairing messages) | **16 KiB** |
| Max frame once ready | **12 MiB + 64** (an 8 MiB image clip as base64 fits) |
| Senders MUST check the encoded frame size against the limit before sending, and refuse instead of sending a frame the other side will reject. | |

A frame over the current limit closes the connection.

## Handshake

The **initiator** is whoever opened the TCP connection. The responder MUST NOT send anything until it
has received the initiator's first frame.

**Reconnecting (pair: false).** Initiator sends `hello_i`. Responder replies with `hello_r`.

**Pairing (pair: true).** Commit, then reveal:

1. Initiator sends `{"t": "commit", "v": 2, "h": "<base64 SHA-256 of the exact hello_i bytes>"}`.
2. Responder replies with `hello_r`.
3. Initiator sends `hello_i` (with `"pair": true`).
4. Responder MUST check `SHA-256(hello_i bytes) == h` before deriving keys or showing a code, and
   close the connection if it doesn't match.

The initiator can't change `hello_i` after seeing `hello_r`, and the responder reveals `hello_r` before
it sees `hello_i`. Neither side can try out hellos to make the codes match, so a man in the middle has
a 1 in 1,000,000 chance per attempt. A responder MUST close a connection whose first frame is a
`pair: true` hello with no commit before it.

```json
{"t": "hello", "v": 2, "id": "<uuid>", "name": "...", "os": "mac|windows",
 "key": "<base64 P-256 identity public key, X9.63 uncompressed, 65 bytes>",
 "eph": "<base64 P-256 ephemeral public key, X9.63, 65 bytes>",
 "pair": false}
```

The responder's hello always has `"pair": false`.

## Keys

Each device has a long-lived P-256 **identity key**. A device is trusted only because of its identity
key, which was confirmed during pairing. The `id` and `name` are labels, not proof.

```
transcript = SHA-256("GW2" || initiator_hello_bytes || responder_hello_bytes)
s1         = ECDH(initiator_eph, responder_eph)          // forward secrecy
s2         = ECDH(initiator_identity, responder_identity) // authentication
okm        = HKDF-SHA256(ikm = s1 || s2, salt = transcript, info = "glass-widgets/2 session", 64 bytes)
key_i2r    = okm[0..32]    // initiator -> responder
key_r2i    = okm[32..64]   // responder -> initiator
```

`*_hello_bytes` are the exact payload bytes of the hello frames as sent.

## Encrypted frames

AES-256-GCM. Nonce = 4 zero bytes followed by a 64-bit big-endian counter that starts at 0 and goes
up by one per frame, separately in each direction. Frame payload = ciphertext || 16-byte tag.

Plaintext starts with one type byte:

| Byte | Meaning |
| --- | --- |
| `0x01` | UTF-8 JSON message |
| `0x02` | file data: 16-byte transfer UUID (RFC 4122 byte order) followed by up to 256 KiB |

JSON messages SHOULD be written without escaping non-ASCII characters, so their size stays close to
their UTF-8 size.

When reconnecting, the first encrypted message each side sends is `{"t":"ready"}`. Decrypting it
proves the other side holds the identity key it claimed. A frame that fails to decrypt closes the
connection.

## Trust decisions

When the hello arrives, each side decides:

| Situation | Result |
| --- | --- |
| Initiator that sent `pair: true` (the user clicked Pair) | Pair |
| Initiator that sent `pair: false` (an automatic reconnect) | Trusted if the peer's **key** matches a paired record, otherwise close. A `pair: true` in the reply is ignored. |
| Responder receiving `pair: true` with a valid commit | Pair, if no other pairing is in progress and the source IP isn't in backoff. Otherwise close. |
| Responder receiving `pair: false` | Trusted if the key matches a paired record, otherwise close |

Paired records are always found **by key**. All per-device state (active connection, status,
transfers, unpair) uses the **record's** id, never the id in the hello. If a trusted peer's hello
carries a different id than its record:

* if no other record has that id, the record's id is updated to the new one;
* otherwise the connection is closed.

## Pairing

* Both devices show a **6-digit code**:
  `code = (first 4 bytes of SHA-256("GW2-pair" || transcript) as big-endian uint32) mod 1,000,000`, zero-padded.
* Each user checks that the codes match and confirms. Each side then sends `{"t":"pair-ok"}`
  (or `{"t":"pair-no"}` to decline). When a side has both sent and received `pair-ok`, it stores
  the peer's identity key, and the connection is ready. If the same id was already paired with a
  different key (the other device was reset), the confirmed pairing replaces it.
* Pairing has an **absolute deadline of 120 s** from when the code is shown. Frames don't extend it,
  and neither side sends pings while pairing.
* Only one pairing at a time. When the user clicks Pair while an incoming request they haven't
  confirmed is waiting, the incoming request is cancelled and the user's pairing starts.
* After an incoming pairing is declined, cancelled or times out, the responder refuses `pair: true`
  from that IP for 30 s, doubling on each repeat up to 10 minutes. It SHOULD bring its pairing UI
  forward at most once every 30 s.

## Limits on unauthenticated connections

* The handshake (connect → ready, or connect → code shown) MUST finish within **15 s**.
* At most **16** connections may be in the connecting or handshaking state at once. New incoming
  connections beyond that are closed immediately.

## Messages (after `ready`)

| Message | Fields |
| --- | --- |
| `status` | `cpu` 0–1, `mem_used`, `mem_total` (bytes), `battery` 0–1 or null, `charging`, `fan` RPM or null, `temp` °C or null, `gpu` 0–1 or null, `down`, `up` (bytes/s). Sent every 3 s. |
| `clip` | `id`, `kind`: `text` (with `text`, max 4 MiB as UTF-8) or `image` (with `png` as base64, max 8 MiB). Empty text is not sent. |
| `file-offer` | `xfer` (UUID string), `name`, `size` (integer bytes). Paired devices accept automatically. |
| `file-end` | `xfer`, `sha256` (hex of the whole file) |
| `file-done` | `xfer`, `ok`, `error` (optional). Sent by the receiver, possibly before `file-end` to reject a transfer. |
| `ping` / `pong` | Keep-alive every 15 s once ready. A ready connection with no frames for 45 s is closed. |
| `unpair` | The other side removed this device. Forget the record this connection belongs to and close. |

Files arrive as `file-offer`, then `0x02` frames in order, then `file-end`.

* A sender that receives `file-done` with `ok: false` MUST stop sending that transfer immediately.
* Transfers belong to the **connection** they started on. When that connection closes, for any
  reason including being replaced by a newer one, its unfinished transfers fail and partial files
  are deleted.
* Received files go to `Downloads/Glass Widgets/`. Names are reduced to a safe last path component
  (at most 200 UTF-8 bytes, no reserved Windows device names) and never overwrite an existing file.
  A file whose size or hash doesn't match is deleted. Saved files are marked as downloaded from the
  network: the `com.apple.quarantine` attribute on macOS, a `Zone.Identifier` stream with `ZoneId=3`
  on Windows.

## Connections

Both sides keep trying to connect to paired devices, with backoff from 2 s up to 60 s.

* Each side tries the record's **last authenticated address** first, then any address a beacon
  reported for that id.
* When a connection becomes ready, the record's host and port are updated from the connection
  (port: the dialed port for outgoing connections, unchanged for incoming ones).
* If two connections to the same device end up ready, each side keeps the one opened by the device
  whose `id` is smaller (comparing the ids' UTF-8 bytes) and closes the other.
* Hosts are stored without IPv6 zone/scope suffixes. IPv4-mapped IPv6 addresses are stored as IPv4.
