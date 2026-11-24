# Unified Inbox (Omnichannel Customer Support) — Full Project Spec

> Audience: an AI coding agent (OpenCode) and the developer (Sief).
> Goal: build an internal Crisp-like system where customer messages from WhatsApp, Instagram and Facebook Messenger arrive in ONE shared inbox, and company employees reply from named accounts.

---

## 1. Context

- Company: **Hilton** (flight ticket agency, office in Kuwait). Used only as seed data, **never hardcode "Hilton" in code or config**.
- Product type: **Internal tool, single company** (not SaaS). But the schema is **Workspace-ready** (see 4.1) so it can become multi-tenant later without a rewrite.
- Users: ~10 employees (agents) + 1 admin. Customers never log in; they talk to the company through WhatsApp / Instagram / Facebook.
- Developer profile: .NET backend developer (ASP.NET Core, C#, EF Core, Identity, concurrency). Familiar with Repository, Unit of Work, Specification, Result pattern, Onion/Clean Architecture. Learning Angular.

## 2. Functional Requirements

### 2.1 Accounts (no self-registration)

- There is **no public register endpoint**. Admin creates agent accounts (first name / display name, email, role).
- Agent receives a temporary password (or invite link), must change it on first login.
- Roles: `Admin`, `Agent`.
- First Admin is created by a database seeder from configuration (email/password from user-secrets / env vars).
- Admin can: create/disable agents, reset passwords, connect/disconnect channels, view all conversations.
- Agent can: see inbox, take conversations, reply, transfer, resolve/reopen, add internal notes.

### 2.2 Inbox (WhatsApp-like UI)

- **Left panel**: conversation list. Each item: customer name, channel icon (WhatsApp / Instagram / Facebook), last message preview, time, unread count, assigned agent name (or "Unassigned").
- **Right panel**: the chat. Header shows customer name, channel, and **the assigned agent**.
- Filters: All / Unassigned / Mine / Resolved; search by customer name or message text.
- Works on mobile browsers (responsive; PWA later).

### 2.3 Assignment & collaboration

- A new inbound conversation is **Unassigned** and shown to all online agents in real time.
- An agent presses **Take** → conversation becomes `Assigned` to them; header shows their name; others see "Taken by Saif".
- **Take must be race-safe**: if two agents press Take at the same time, exactly one succeeds, the other gets a clear "already taken by X" response (optimistic concurrency with `RowVersion`).
- **Any agent may open and reply in any conversation** (open model). Every outgoing message records the agent who sent it, and everyone sees the sender name on each message.
- When another agent sends a message in a conversation assigned to someone else, a system event is logged and shown ("Doha joined the conversation").
- **Presence & typing**: when an agent opens a conversation, other agents see "Doha is viewing"; while typing, "Doha is typing…". Purpose: reduce double replies.
- Transfer: assigned agent can transfer to another agent (system event logged).
- Resolve / Reopen. A new inbound message on a Resolved conversation reopens it (and goes back to the previous assignee, or Unassigned if they are disabled).
- The **customer never sees agent names** by default; they only talk to the company account. (Optional later: signature in message text.)

### 2.4 Channels

- WhatsApp (WhatsApp Business **Cloud API**), Instagram Messaging API, Facebook Messenger Platform — all via **Meta Graph API webhooks + send API**.
- Text first; then images/documents/audio.
- **24-hour window**: free-form replies are only allowed within 24h of the customer's last inbound message. Outside the window: WhatsApp requires an approved **template message**; Instagram/Messenger have restricted tags. UI must disable the composer and explain why when the window is closed.
- Delivery status for outbound messages: `Pending → Sent → Delivered → Read | Failed` (from Meta status webhooks).

### 2.5 After MVP (nice to have)

Canned replies, tags, internal notes, contact merge across channels, ticket/booking info linked to a contact, reports (response time, per-agent load), auto-assignment (round robin), push notifications, business hours + auto-reply.

## 3. Non-Functional Requirements

- Webhooks respond **HTTP 200 within a few seconds**; heavy work is done asynchronously (in-process queue + hosted service).
- Webhook processing is **idempotent** (Meta retries). Unique index on `(ChannelId, ExternalMessageId)`.
- Verify the Meta signature (`X-Hub-Signature-256`, HMAC-SHA256 with App Secret) on every POST webhook; verify the GET challenge with the verify token.
- Channel access tokens are **encrypted at rest** (ASP.NET Core Data Protection) and never logged or returned by the API.
- Webhooks need a **public HTTPS URL** (dev: ngrok / Cloudflare Tunnel).
- Structured logging (Serilog), correlation id per webhook.
- All times stored in **UTC**.
- Meta API version is **configurable** (appsettings), not hardcoded. The agent must check current Meta docs for payload shapes and endpoints.

## 4. Architecture

### 4.1 Tech stack

| Layer | Choice |
|---|---|
| Runtime | .NET 8 (LTS) or newer |
| API | ASP.NET Core Web API (controllers or minimal APIs, choose controllers) |
| Real time | SignalR |
| Auth | ASP.NET Core Identity + JWT (access token) + refresh token |
| DB | SQL Server + EF Core (Code First migrations) |
| Background | `BackgroundService` + `System.Threading.Channels` |
| Logging | Serilog |
| Validation | FluentValidation |
| Mapping | Mapperly or manual mapping (no heavy magic) |
| Tests | xUnit, FluentAssertions, Testcontainers (SQL Server) for integration tests |
| Frontend | Angular (standalone components, SignalR client `@microsoft/signalr`) — built AFTER the backend MVP |

Patterns: Clean/Onion Architecture, Result pattern (no exceptions for business failures), Repository + Unit of Work only where it adds value (EF Core's DbContext is already a UoW — keep repositories thin or use Specification for complex queries). CQRS-lite with MediatR is optional; prefer simple application services.

### 4.2 Solution structure

```
src/
  Inbox.Domain/            # entities, enums, domain events, Result type (no dependencies)
  Inbox.Application/       # use cases/services, DTOs, interfaces (IChannelAdapter, IInboxNotifier...), validators
  Inbox.Infrastructure/    # EF Core, Identity, Meta adapters, token encryption, email, background queue
  Inbox.Api/               # controllers, webhooks endpoints, SignalR hubs, auth config, DI, Program.cs
tests/
  Inbox.Domain.Tests/
  Inbox.Application.Tests/
  Inbox.IntegrationTests/
docs/
  unified-inbox-spec.md    # this file
```

### 4.3 System diagram

```mermaid
flowchart LR
    subgraph Customers
        WA[WhatsApp]
        IG[Instagram]
        FB[Facebook Messenger]
    end

    subgraph Meta
        META[Meta Graph API<br/>Webhooks + Send API]
    end

    WA --> META
    IG --> META
    FB --> META

    META -- "POST /webhooks/{channel}" --> API

    subgraph Backend [ASP.NET Core]
        API[Webhook Endpoints<br/>verify signature, enqueue, 200 OK]
        Q[In-memory Queue<br/>Channel&lt;T&gt;]
        W[Inbound Processor<br/>BackgroundService]
        AD[Channel Adapters<br/>WhatsApp / Instagram / Facebook]
        APP[Application Services<br/>Conversations, Messages, Agents]
        HUB[SignalR Hub]
        DB[(SQL Server)]
    end

    API --> Q --> W
    W --> AD
    W --> APP
    APP --> DB
    APP --> HUB
    APP -- "send reply" --> AD
    AD -- "Send API" --> META

    HUB <--> UI[Agent Dashboard<br/>Angular]
    UI -- "REST + JWT" --> APP
```

### 4.4 Channel Adapter pattern

Each channel implements one interface. Everything above it is channel-agnostic.

```csharp
public interface IChannelAdapter
{
    ChannelType Type { get; }

    // Webhook side
    bool VerifySignature(string rawBody, string signatureHeader, Channel channel);
    IReadOnlyList<InboundEvent> ParseWebhook(string rawBody);   // messages + status updates, normalized

    // Send side
    Task<SendResult> SendTextAsync(Channel channel, string recipientExternalId, string text, CancellationToken ct);
    Task<SendResult> SendMediaAsync(Channel channel, string recipientExternalId, OutboundMedia media, CancellationToken ct);
    Task<SendResult> SendTemplateAsync(Channel channel, string recipientExternalId, TemplateMessage template, CancellationToken ct); // WhatsApp
}
```

`InboundEvent` is a normalized record: `ChannelType`, `ExternalContactId`, `ContactDisplayName?`, `ExternalMessageId`, `Kind` (Message | StatusUpdate), `Text?`, `Media?`, `Timestamp`, `Status?`.
An `IChannelAdapterFactory` resolves the adapter by `ChannelType`. Adding Telegram later = one new adapter class.

## 5. Domain Model

### 5.1 ERD

```mermaid
erDiagram
    WORKSPACE ||--o{ AGENT : has
    WORKSPACE ||--o{ CHANNEL : has
    WORKSPACE ||--o{ CONTACT : has
    WORKSPACE ||--o{ CONVERSATION : has
    CONTACT ||--o{ CONTACT_IDENTITY : "known as"
    CHANNEL ||--o{ CONTACT_IDENTITY : "scoped to"
    CONTACT ||--o{ CONVERSATION : "talks in"
    CHANNEL ||--o{ CONVERSATION : "via"
    AGENT ||--o{ CONVERSATION : "assigned to"
    CONVERSATION ||--o{ MESSAGE : contains
    CONVERSATION ||--o{ CONVERSATION_EVENT : logs
    AGENT ||--o{ MESSAGE : sends
    AGENT ||--o{ CONVERSATION_EVENT : triggers
    MESSAGE ||--o{ MESSAGE_ATTACHMENT : has
    CONVERSATION ||--o{ INTERNAL_NOTE : has
    AGENT ||--o{ INTERNAL_NOTE : writes

    WORKSPACE {
        guid Id PK
        string Name
        datetime CreatedAtUtc
    }
    AGENT {
        guid Id PK "Identity user id"
        guid WorkspaceId FK
        string DisplayName
        string Email
        string Role "Admin | Agent"
        bool IsActive
        string PresenceStatus "Online | Away | Offline"
        datetime CreatedAtUtc
    }
    CHANNEL {
        guid Id PK
        guid WorkspaceId FK
        string Type "WhatsApp | Instagram | Facebook"
        string DisplayName
        string ExternalAccountId "phone_number_id / page id / ig id"
        string EncryptedAccessToken
        string WebhookVerifyToken
        string EncryptedAppSecret
        bool IsActive
        datetime CreatedAtUtc
    }
    CONTACT {
        guid Id PK
        guid WorkspaceId FK
        string DisplayName
        string AvatarUrl
        datetime CreatedAtUtc
    }
    CONTACT_IDENTITY {
        guid Id PK
        guid ContactId FK
        guid ChannelId FK
        string ExternalId "wa phone / PSID / IGSID"
        string Username "optional"
    }
    CONVERSATION {
        guid Id PK
        guid WorkspaceId FK
        guid ContactId FK
        guid ChannelId FK
        guid AssignedAgentId FK "nullable"
        string Status "Open | Resolved"
        datetime LastInboundAtUtc
        datetime LastMessageAtUtc
        string LastMessagePreview
        int UnreadCount
        datetime WindowExpiresAtUtc
        byte[] RowVersion "concurrency token"
        datetime CreatedAtUtc
    }
    MESSAGE {
        guid Id PK
        guid ConversationId FK
        string Direction "Inbound | Outbound"
        string SenderType "Customer | Agent | System"
        guid SenderAgentId FK "nullable"
        string Type "Text | Image | Document | Audio | Video | Template | Unsupported"
        string Text
        string ExternalMessageId "unique per channel"
        string DeliveryStatus "Pending | Sent | Delivered | Read | Failed"
        string FailureReason
        datetime CreatedAtUtc
    }
    MESSAGE_ATTACHMENT {
        guid Id PK
        guid MessageId FK
        string FileName
        string ContentType
        long SizeBytes
        string StoragePath
        string ExternalMediaId
    }
    CONVERSATION_EVENT {
        guid Id PK
        guid ConversationId FK
        string Type "Created | Taken | Joined | Assigned | Transferred | Released | Resolved | Reopened"
        guid ActorAgentId FK "nullable"
        guid TargetAgentId FK "nullable"
        datetime CreatedAtUtc
    }
    INTERNAL_NOTE {
        guid Id PK
        guid ConversationId FK
        guid AgentId FK
        string Text
        datetime CreatedAtUtc
    }
```

### 5.2 Indexes & constraints (must-have)

- `ContactIdentity`: unique `(ChannelId, ExternalId)`.
- `Message`: unique filtered index `(ConversationId, ExternalMessageId)` where `ExternalMessageId IS NOT NULL`; also a lookup index on `ExternalMessageId` (for status webhooks).
- `Conversation`: index `(WorkspaceId, Status, LastMessageAtUtc DESC)`; index `(AssignedAgentId, Status)`; one **active (Open) conversation per (ContactId, ChannelId)** (filtered unique index where `Status = 'Open'`).
- `Conversation.RowVersion` configured as `IsRowVersion()`.
- Enums stored as strings.
- Soft-disable agents (`IsActive = false`), never hard-delete (messages reference them).

### 5.3 Conversation lifecycle

```mermaid
stateDiagram-v2
    [*] --> OpenUnassigned: first inbound message
    OpenUnassigned --> OpenAssigned: Take
    OpenAssigned --> OpenAssigned: Transfer
    OpenAssigned --> OpenUnassigned: Release
    OpenUnassigned --> Resolved: Resolve
    OpenAssigned --> Resolved: Resolve
    Resolved --> OpenAssigned: inbound message / Reopen (previous assignee active)
    Resolved --> OpenUnassigned: inbound message / Reopen (no assignee)
```

## 6. Key Flows

### 6.1 Inbound message

```mermaid
sequenceDiagram
    participant C as Customer
    participant M as Meta
    participant A as Webhook Endpoint
    participant Q as Queue
    participant P as Inbound Processor
    participant DB as SQL Server
    participant H as SignalR Hub
    participant U as Agents (browsers)

    C->>M: sends message
    M->>A: POST /webhooks/whatsapp
    A->>A: verify X-Hub-Signature-256
    A->>Q: enqueue raw payload
    A-->>M: 200 OK
    Q->>P: dequeue
    P->>P: adapter.ParseWebhook() → InboundEvent[]
    P->>DB: find/create Contact + Identity (idempotent)
    P->>DB: find open Conversation or create (event: Created)
    P->>DB: insert Message (skip if ExternalMessageId exists)
    P->>DB: update LastInboundAt, WindowExpiresAt, UnreadCount, preview
    P->>H: notify
    H-->>U: ConversationCreated / MessageReceived
```

### 6.2 Take (race-safe)

```mermaid
sequenceDiagram
    participant S as Agent Saif
    participant D as Agent Doha
    participant API as API
    participant DB as DB

    S->>API: POST /conversations/{id}/take
    D->>API: POST /conversations/{id}/take
    API->>DB: UPDATE ... WHERE Id=@id AND AssignedAgentId IS NULL (RowVersion check)
    DB-->>API: Saif succeeds
    API->>DB: UPDATE ... (Doha) → DbUpdateConcurrencyException
    API-->>S: 200 (assigned to you)
    API-->>D: 409 Conflict (already taken by Saif)
    API-->>S: SignalR ConversationAssigned (broadcast to all)
```

Implementation note: load conversation, check `AssignedAgentId == null`, set it, `SaveChanges`. Catch `DbUpdateConcurrencyException` → reload → return `Result.Failure(AlreadyTaken(agentName))`.

### 6.3 Outbound reply

1. Agent `POST /conversations/{id}/messages` with text.
2. Validate: conversation exists, channel active, **24h window open** (else 422 `WindowClosed`).
3. Insert `Message` (`Outbound`, `SenderAgentId = current agent`, `DeliveryStatus = Pending`).
4. If the sender is not the assignee: add `ConversationEvent(Joined)` once per agent per conversation.
5. Broadcast `MessageReceived` (own echo) via SignalR immediately (optimistic UI).
6. Adapter sends via Meta; save `ExternalMessageId`, status `Sent` (or `Failed` + reason). Broadcast `MessageStatusUpdated`.
7. Meta status webhooks later update `Delivered` / `Read`.

## 7. API Surface (REST)

All endpoints require JWT unless noted. Base path `/api`. Responses use a consistent problem-details format for errors.

### Auth

- `POST /auth/login` (anonymous) → `{accessToken, refreshToken, agent}`
- `POST /auth/refresh` (anonymous)
- `POST /auth/change-password`
- `POST /auth/logout`

### Agents (Admin only, except `me`)

- `GET /agents/me`
- `GET /agents` (Admin; Agents also need a basic list for transfer → return minimal fields)
- `POST /agents` (Admin) — create agent, returns temporary password once
- `PUT /agents/{id}` — name / role
- `POST /agents/{id}/deactivate` / `activate`
- `POST /agents/{id}/reset-password`
- `PUT /agents/me/presence`

### Channels (Admin)

- `GET /channels`, `POST /channels`, `PUT /channels/{id}`, `DELETE /channels/{id}` (deactivate)
- Tokens are write-only (never returned).

### Conversations

- `GET /conversations?filter=all|unassigned|mine|resolved&channel=&search=&cursor=&pageSize=` (cursor pagination)
- `GET /conversations/{id}`
- `GET /conversations/{id}/messages?before=&pageSize=`
- `POST /conversations/{id}/take`
- `POST /conversations/{id}/release`
- `POST /conversations/{id}/transfer` `{targetAgentId}`
- `POST /conversations/{id}/resolve` / `reopen`
- `POST /conversations/{id}/read` (reset unread)
- `POST /conversations/{id}/messages` `{text}` or `multipart/form-data` (`file` part, optional `text` caption; images and documents — phase 6)
- `POST /conversations/{id}/template-messages` `{name, languageCode, bodyParameters[], category?}`
- `POST /messages/{messageId}/retry` — finish a failed outbound send (phase 6)
- `GET /attachments/{attachmentId}` — the stored file behind an attachment (phase 6)
- `GET/POST /conversations/{id}/notes` (post-MVP)

### Webhooks (anonymous, signature-protected)

- `GET  /api/webhooks/whatsapp` | `POST /api/webhooks/whatsapp`
- `GET  /api/webhooks/instagram` | `POST /api/webhooks/instagram`
- `GET  /api/webhooks/facebook` | `POST /api/webhooks/facebook`
- Resolve the `Channel` row by the external account id in the payload to get the right secret.

The routes are under `/api`, like every other endpoint in this API. Meta cannot present a JWT, so the
authentication is Meta's own signature over the raw request body, checked with the secret of the channel
the payload's phone number id resolves to.

## 8. SignalR

Hub: `/hubs/inbox` (JWT via query string `access_token` for WebSockets).

**Audiences**: every connection of a workspace sees workspace events; a thread's events go only to the
connections that currently have that thread open. Implemented with an in-memory connection registry
(`InboxConnectionRegistry`) that maps connection → workspace, and conversation → open connections, and
sends with `IHubClients.Clients(connectionIds)`.

**Implementation deviation — groups replaced by a connection registry.** The design above calls for
SignalR groups (`workspace:{workspaceId}`, `conversation:{id}`). Under the in-memory
`TestServer` used by the integration tests, `DefaultHubLifetimeManager` accepts
`Groups.AddToGroupAsync` without error but keeps zero group memberships, so every `Clients.Group(...)`
send is dropped while `Clients.Caller(...)` and `Clients(connectionIds)` deliver normally. The registry
reproduces the two audiences exactly and is verifiable end to end today; a backplane such as Redis
will be needed before more than one API instance can serve the same dashboard.

**Token lifetime and reconnecting.** The access token lives 15 minutes (`Jwt:AccessTokenMinutes`) and a
refresh token 14 days. The contract the dashboard depends on:

- The token is validated when a connection is **established** - negotiate and the first request on the
  transport. An expired token is refused with `401`, on the hub exactly as on any other route.
- A connection that is already established is **not** torn down when the token expires, because the
  handshake is a single long-lived HTTP request. The 15-minute lifetime therefore bounds how long a
  connection can *start*, not how long one can last.
- So the client refreshes through `accessTokenFactory`: on every negotiate, and on every reconnect after
  a failure, the factory is called again and is expected to return a token that is still valid. A
  reconnect loop with `401`s is what an expired factory return looks like.
- When the refresh token is also past its expiry the only way forward is a new login.
- `Jwt:...:ClockSkew` allows 30 seconds, so a token can be rejected a moment before its stated `exp`.

Pinned by `HubTokenExpiryTests`: an expired token cannot negotiate a connection, a valid one can, and
the refusal is identical on `/api/conversations` - so the hub is not a way around the token's lifetime.

**Server → client events**

| Event | Payload | Sent to |
|---|---|---|
| `ConversationCreated` | conversation summary | workspace |
| `ConversationUpdated` | summary (preview, unread, status) | workspace |
| `ConversationAssigned` | `{conversationId, agentId, agentName}` | workspace |
| `MessageReceived` | message DTO (carries its `conversationId`) | thread viewers + workspace summary update |
| `MessageStatusUpdated` | `{messageId, status}` | thread viewers |
| `AgentViewing` / `AgentLeft` | `{conversationId, agentId, agentName}` | thread viewers |
| `AgentTyping` | `{conversationId, agentId, agentName}` | other thread viewers |
| `AgentPresenceChanged` | `{agentId, status}` | workspace |

**Client → server methods**: `OpenConversation(id)`, `CloseConversation(id)`, `Typing(id)`.
Viewers are tracked in a thread-safe in-memory store (`ConcurrentDictionary`) keyed by conversation, cleaned up on disconnect. (Single server instance assumed; Redis backplane is a later concern.)

## 9. Security Checklist

- No register endpoint; lockout enabled; password policy enforced; forced change on first login.
- JWT short-lived (15 min) + refresh token (rotated, stored hashed).
- Authorization policies: `AdminOnly`, `AgentOrAdmin`.
- Webhook signature verification mandatory; reject on mismatch with 401 and log.
- Encrypt channel tokens/secrets with Data Protection; never log tokens or full payloads containing PII at Information level.
- CORS limited to the Angular origin.
- Rate limiting on login and webhooks.
- Validate and size-limit uploads; store outside web root; whitelist content types. The type is sniffed from the bytes, never the declared MIME.
- Per-endpoint request-body ceilings (`RequestSizeLimits`: 2 MB default, 1 MB webhook, media-tied for the file send), refused with `413` before the body is read.
- Secrets via user-secrets (dev) / environment variables or a vault (prod).

## 10. Implementation Phases (do them in order, each ends with a working, tested state)

### Phase 0 — Skeleton

- Create solution, 4 projects + test projects, references following dependency rule (Domain ← Application ← Infrastructure/Api).
- Serilog, health check endpoint, Swagger, global exception handler → ProblemDetails, Result type.
- **Done when**: solution builds, `/health` returns 200, CI-ready `dotnet test` runs.

### Phase 1 — Data & Auth

- Entities, EF configurations (Fluent API), initial migration, seeder (Workspace "Default" name from config, first Admin).
- Identity with `Agent` extending `IdentityUser<Guid>`; JWT + refresh tokens; login/refresh/change-password; Admin create/deactivate agent; no register endpoint.
- **Done when**: Admin can log in, create an agent, agent logs in and is forced to change password; integration tests pass.

### Phase 2 — Conversations core (no Meta yet)

- Fake channel (`ChannelType.Test`) + dev-only endpoint `POST /dev/simulate-inbound` to inject inbound messages.
- Inbound processor with queue, contact/conversation/message creation, idempotency.
- Conversation list/detail/messages endpoints, take/release/transfer/resolve/reopen, events, **RowVersion concurrency test** (two parallel takes → one 200, one 409).
- Outbound send via a fake adapter.
- **Done when**: full flow works through the simulator and integration tests cover take-race and idempotency.

**Status: done.** Decisions taken while building it:

- The simulator is mapped at `/api/dev/simulate-inbound` (the `/api` prefix matches every other endpoint), is removed from MVC outside Development by `DevOnlyControllerFeatureProvider`, and requires an admin token.
- It answers `202 Accepted` once queued; `InboundProcessorWorker` stores the message. The queue is the same durable webhook-events outbox the real providers use, so a simulated message survives a restart exactly like a verified one.
- Idempotency is enforced by the unique index on `(ChannelId, ExternalMessageId)`, with a pre-check and one retry; the pre-check alone would not survive two workers racing.
- Taking a conversation you already own returns `200` (the UI fires it from two places); taking one owned by anyone else returns `409 conversation.already_taken` — **including for admins**, who use `transfer` so the event history never pretends nobody was working on it.
- `resolve` keeps the assignee so `reopen` hands the thread back; reopening releases it if the owner has been deactivated.
- A new inbound message on a resolved conversation reopens that thread rather than opening a second one.
- Outbound replies are stored before the adapter is called and only allowed inside the 24-hour window; `TestChannelAdapter` fails on demand when the text starts with `/fail`.
- `WebApplicationFactory` never calls `IHost.StartAsync`, so `ApiFactory` starts the hosted services itself — otherwise the queue worker never runs and the async path cannot be tested.

### Phase 3 — SignalR

- Hub, groups, all events from section 8, viewing/typing, presence.
- **Done when**: two browser tabs / test clients see assignment, new messages and viewing/typing in real time.

**Status: done.** Decisions taken while building it:

- **Groups were replaced by a connection registry** (see the deviation note in section 8): group membership does not survive in the in-memory test host, so the audiences are resolved to connection ids and sent with `Clients(connectionIds)`. Behaviour is unchanged; the transport is.
- `InboxNotifier` is the publish port in Application; `SignalRInboxNotifier` is the adapter registered by the Api host, so Application and Infrastructure stay unaware of SignalR.
- Events carry the workspace id as a parameter instead of resolving it per call, because one action usually raises several events (a new message updates the list row and the open thread).
- Every announcement costs one extra read to rebuild the denormalised list row (contact name, channel, owner, window state) that only a query can produce. A client that misses an event just refetches, so delivery is best-effort by design.
- `ConversationMessageResponse` gained `ConversationId`, because the same DTO is the payload of `MessageReceived` and the client has to know which thread it belongs to.
- `SendMessage` raises `MessageReceived` for the thread viewers and a list update for the workspace; `MarkRead` announces too, because `ExecuteUpdate` bypasses the change tracker.
- Inbound messages raise `MessageReceived` only. `MessageStatusUpdated` describes outbound delivery, not an inbound arrival.
- The token is read from `?access_token=` for the hub path only; every other route still requires the `Authorization` header. It never reaches the log: `AccessTokenLoggingTests` reads the API's own log file and asserts the hub requests are there while the token is not.
- Covered by 11 integration tests in `LiveUpdateTests`: per-thread isolation, assignment, list updates, viewing/typing, presence, disconnect cleanup, and rejecting an anonymous connection.

### Phase 4 — WhatsApp (real)

- GET verify + POST webhook with signature check, WhatsApp adapter (parse text + statuses, send text), 24h window enforcement, status updates (Sent/Delivered/Read/Failed), template message sending.
- Document local setup with a tunnel (ngrok / Cloudflare) in README.
- **Done when**: a real WhatsApp test number can chat with the dashboard both ways.

**Status: done except the live leg.** Everything on this side of the wire is built and tested against
recorded payloads; the one thing no automated test can prove is a conversation with a real number,
which needs a WhatsApp Business account, an app, a phone number and Business Verification - the
operator's side of the setup, not code. See "Meta Setup Notes" below.

Decisions taken while building it:

- **The webhook authenticates with Meta's signature, not a token.** It is `AllowAnonymous` because Meta
  cannot present a JWT, so the body is read as raw text, `metadata.phone_number_id` resolves the
  channel, and only then is `X-Hub-Signature-256` checked with that channel's app secret. Nothing is
  parsed into the application before the check, and the body is never re-serialised, because that would
  change the bytes and break the HMAC.
- A payload with no phone number id is `400` (nothing can be routed or verified). One for an unknown or
  **deactivated** channel is `200` and dropped with a log line: Meta only retries non-2xx, and a retry
  cannot make an unattributable payload attributable.
- The verification handshake matches the presented token against **every** WhatsApp channel, because
  Meta does not say which channel it is verifying and there is exactly one verify token per channel.
- Statuses arrive out of order and are re-sent, so `ProcessStatusAsync` matches on channel **and**
  provider message id, moves a message forward only, treats `Failed` as terminal, and ignores repeats.
  Each accepted change raises `MessageStatusUpdated` to the thread viewers.
- The route is `/api/webhooks/whatsapp`, under `/api` like every other endpoint; the spec's
  `/webhooks/...` predates the API prefix convention.
- Templates are a separate endpoint rather than a flag on the reply, because the window is exactly what
  makes them different. `bodyParameters` are positional (`{{1}}`, `{{2}}`), and an empty list sends no
  `components` field at all, which the provider rejects.
- The app secret, access token and verify token are stored per channel under the same
  `Inbox.ChannelCredentials.v1` protector as the rest of the channel secrets; `IChannelSecrets` is how
  the adapter reads them, so no adapter touches encryption.
- `WhatsAppGraphClient` has **no retry logic**. A failed reply is stored on the message and an agent
  decides what to do; silently resending could duplicate a message the customer already received.
- Media is recorded by type with its caption so the thread stays readable; the file itself is phase 6.
- Media in a status payload (`conversation`, `pricing`) is parsed and ignored rather than rejected,
  because Meta adds fields without warning and a strict parser would drop real deliveries.
- The integration tests replace the graph host with `StubGraphHandler` and read recorded payloads from
  `tests/Fixtures`, so nothing in the suite reaches Meta. `ApiFactory` sets `Meta:GraphApiVersion`,
  because a send is refused when it is missing.
- **Durable Webhook Outbox and Asynchronous Processing**:
  - The webhook endpoint (`POST /api/webhooks/whatsapp`) only verifies the signature/channel and durably appends the raw payload to the `WebhookEvents` table before returning `200 OK`.
  - An `InboundWakeupSignal` alerts `InboundProcessorWorker`, which claims batches with pessimistic row locking (`ClaimedAtUtc`), processes idempotently, recovers stale claims (> 5 min), and schedules retries (`0s, 2s, 5s, 15s, 30s`).
  - Terminal failures set `IsFailed = true` with the final error reason.
- **Configurable Retention & Failed Deliveries Management**:
  - Processed events are retained for 14 days (`Inbound:ProcessedRetentionDays`), failed/poison events for 90 days (`Inbound:FailedRetentionDays`). Purging runs hourly in bounded batches (`Inbound:PurgeBatchSize = 500`).
  - Admins can inspect and re-enqueue failed deliveries: `GET /api/admin/webhook-events/failed` and `POST /api/admin/webhook-events/{id}/retry`.
- **Split Webhook Rate Limiting**:
  - Valid signed deliveries use a high instance ceiling (`RateLimiting:WebhookAcceptedPermitLimit = 10000/min`).
  - Unauthenticated / forged requests use a strict per-IP window (`RateLimiting:WebhookFailurePermitLimit = 20/min`) returning `429` with `Retry-After`.
- **Filtered Unique Joined Index**:
  - `IX_ConversationEvents_ConversationId_ActorAgentId_Joined` on `[Type] = N'Joined' AND [ActorAgentId] IS NOT NULL` enforces that an agent has at most one Joined event per conversation, safely handling concurrent replies.
- **SignalR Live Session Termination**:
  - Deactivating an agent or resetting their password immediately disconnects live SignalR connections via `Context.Abort()` and broadcasts `AgentLeft` to active thread viewers.
- **Production Admin Bootstrap**:
  - `seed-admin` CLI command (`dotnet run --project src/Inbox.Api -- seed-admin`) applies EF migrations and idempotently seeds the initial administrator outside Development, setting `MustChangePassword = true` on first creation.
- Covered by integration tests across outbox persistence, retention, failed delivery retries, production bootstrap, rate limiting, and session drops.

### Phase 5 — Instagram & Facebook

- Two more adapters implementing `IChannelAdapter`; no changes to Application/Domain beyond config.
- **Done when**: both channels chat end-to-end.

### Phase 6 — Media

- Receive/download media from Meta, store files, attachments in messages; send images/documents. Size and type limits.

**Status: done.** Decisions taken while building it:

- **Inbound files download inside the outbox worker, not in the webhook.** The endpoint answers `200`
  once the raw payload is durable; the worker then resolves the media (`GET /{MEDIA_ID}` answers
  `url`, `mime_type`, `sha256`, `file_size`; the URL is valid for 5 minutes and is fetched with the
  channel's bearer token), reads the bytes capped at the ceiling, and cross-checks the sha256 Meta
  advertised against what arrived, so a truncated or altered transfer is refused rather than stored.
  A media id stays resolvable for 30 days from the API (7 days from a webhook), which is why a
  download that could not be completed fails the event for retry instead of being recorded as a
  file we chose not to keep.
- **Kept kinds are images, documents and audio.** Anything else (video, stickers, unknown) is
  recorded as a `NotStored` attachment with placeholder text on the message — the reason is in the
  row, so `GET /api/attachments/{id}` answers `410` with something an agent can act on rather than a
  bare refusal. Bytes live under `Media:RootPath`, outside the web root, and that endpoint is the
  only route to them.
- **The type is decided by the bytes** (`FileSignature`), never the declared MIME: Meta declares
  voice notes `audio/ogg; codecs=opus`, and browsers send `application/octet-stream` for anything
  they do not recognise. Office formats collapse to the ZIP/OLE families and are mapped back to a
  concrete type by extension. The stored file's extension comes from the detected type too, so a
  `.html` name on text bytes cannot become a file a browser would execute.
- **Outbound is images and documents only** — the agreed scope; audio stays inbound. A send is
  `multipart/form-data` on `POST /api/conversations/{id}/messages`, and it walks the sequence Meta
  requires: the file is uploaded first (`POST /{PHONE_NUMBER_ID}/media` with `messaging_product`,
  `type`, `file`, answering `{"id"}`), then the message references that id — `image: {id, caption}` /
  `document: {id, caption, filename}`. Captions are at most 1024 characters, the filename keeps its
  extension, and `recipient_type` is optional and omitted.
- **A send has its own ceilings** (`Media:Outbound`): 5 MB for an image (Meta's own image limit) and
  16 MB for a document, deliberately below the storage ceilings — a send buffers the file in memory
  to sniff it and hand it to the provider's upload endpoint, while a customer's document on its way
  to disk is allowed to be far larger. WebP is supported by Meta but deliberately not enabled.
- **A failed send can be finished, never silently retried.** `POST /api/messages/{messageId}/retry`
  reruns every guard of a fresh send — open window, active channel, reachable contact, the outbound
  ceiling against the same bytes — and keeps the original sender of record, the thread position and
  the unread counts: only the delivery status moves, and only `MessageStatusUpdated` is announced.
  Only a failed outbound message with exactly one attachment is retryable; resending text is a new
  reply, which the ordinary send route is for.
- **Request bodies are bounded per endpoint** (`RequestSizeLimits`): 2 MB by default, 1 MB for the
  webhook — deliberately not configurable above that, because the endpoint is anonymous and buffers
  the whole body before the signature can be checked — and the media ceiling plus the multipart
  envelope for the file send. A request that declares more is refused with `413 request.too_large`
  before a byte is read, and `IHttpMaxRequestBodySizeFeature` covers what a chunked request could
  hide on a real Kestrel host.

### Phase 7 — Angular dashboard

- Login, inbox (left list + right chat), filters, search, take/transfer/resolve, live updates through SignalR, viewing/typing indicators, admin pages (agents, channels), responsive layout for mobile.

### Phase 8 — Polish

- Canned replies, internal notes, tags, unread/notification sounds, basic reports, auto-assignment, business hours auto-reply, Docker + deployment guide.

## 11. Testing Strategy

- **Domain/Application unit tests**: conversation state transitions, window calculation, assignment rules.
- **Integration tests** (WebApplicationFactory + Testcontainers SQL Server): auth flow, take race condition, webhook idempotency (same payload twice → one message), signature rejection, outbound window enforcement.
- **Adapter tests**: feed recorded sample Meta payloads (stored under `tests/Fixtures/`) and assert normalized `InboundEvent`s.

`dotnet test` runs everything. The integration tests start a throwaway SQL Server container through
Testcontainers, so they need a running Docker daemon and pull `mcr.microsoft.com/mssql/server:2022-latest`
on first run. One container is shared by the whole suite, so the tests run serially: Identity's lockout
counters are per account, and parallel logins against the same account would trip them.

No test contacts Meta. `ApiFactory` swaps the graph host for `StubGraphHandler`, which answers with the
JSON shape the real one does and records every request, so payload and failure handling can be asserted
without a Meta account. That means a live end-to-end check stays a manual step: send a message from a
real number, watch it arrive in the dashboard, reply, and confirm `Sent` → `Delivered` → `Read`.

## 12. Configuration (appsettings / env)

```json
{
  "ConnectionStrings": { "Default": "..." },
  "Jwt": { "Issuer": "", "Audience": "", "SigningKey": "", "AccessTokenMinutes": 15 },
  "Seed": { "WorkspaceName": "", "AdminEmail": "", "AdminDisplayName": "", "AdminPassword": "" },
  "Meta": { "GraphApiVersion": "<set from current Meta docs>", "GraphBaseUrl": "https://graph.facebook.com" },
  "Cors": { "AllowedOrigins": [ "http://localhost:4200" ] },
  "Media": {
    "RootPath": "",
    "MaxFileSizeBytes": 104857600,
    "DownloadInboundMedia": true,
    "Images": { "MaxSizeBytes": 5242880, "AllowedContentTypes": [ "image/jpeg", "image/png" ] },
    "Documents": { "MaxSizeBytes": 104857600, "AllowedContentTypes": [ "..." ] },
    "Audio": { "MaxSizeBytes": 16777216, "AllowedContentTypes": [ "..." ] },
    "Outbound": { "MaxImageBytes": 5242880, "MaxDocumentBytes": 16777216 }
  },
  "RequestSizeLimits": {
    "DefaultMaxBytes": 2097152,
    "WebhookMaxBytes": 1048576
  },
  "RateLimiting": {
    "LoginPermitLimit": 30,
    "LoginWindowSeconds": 60,
    "RefreshPermitLimit": 60,
    "RefreshWindowSeconds": 60,
    "WebhookPermitLimit": 600,
    "WebhookWindowSeconds": 60
  }
}
```

The rate limits are per IP because the limiter runs before the request body is read, so the account is
not known yet. When the whole office shares one public IP, raise `LoginPermitLimit`; brute-force
protection is the Identity lockout (5 failures, then 15 minutes), not the per-IP counter.

**Implementation deviation — the webhook policy is one global bucket, not per IP.** Meta's webhook
traffic arrives from a handful of addresses, so partitioning it by IP would give the isolation of a
single shared counter while looking like per-caller isolation. As configured, `WebhookPermitLimit`
(600/minute) is a flood ceiling for the whole instance, not a per-channel allowance: a burst on one
number can spend the budget for the others, and Meta retries what it gets refused, so a rejection is
not free. If that ceiling is ever reached in anger, the fix is to move the limit behind the verified
payload - partition on the `phone_number_id` the signature check has already resolved - not to raise
the number. `RateLimitingTests` proves the limiter is wired up at all, which the rest of the suite
cannot: every other host raises the limits so the tests do not throttle themselves.

Rejected requests carry `Retry-After` with the remainder of the window, so a client can back off
instead of retrying into the limit.

No real secrets committed. Provide `appsettings.Development.json.example`.

## 13. Meta Setup Notes (for the developer, not the agent)

1. Create a Meta Developer app + Meta Business account; start **Business Verification** early (can take time).
2. WhatsApp: add the WhatsApp product, register a dedicated phone number (not already used on the normal WhatsApp app), get `phone_number_id` and a permanent system-user token.
3. Facebook/Instagram: connect a Facebook Page and the Instagram professional account; request `pages_messaging`, `instagram_manage_messages` (App Review is needed for production use with real customers; for internal use with the app owner's own accounts, development mode may be enough — verify in Meta docs).
4. Configure webhook callback URLs and verify tokens per product.
5. Prepare WhatsApp **message templates** (e.g., booking confirmation, follow-up) for conversations outside the 24h window.

What the API needs from that work, concretely:

| From Meta | Goes where |
| --- | --- |
| Phone number id | `externalAccountId` of a WhatsApp channel |
| Permanent system-user access token | channel `accessToken` |
| App secret | channel `appSecret` |
| Any string you choose | channel `webhookVerifyToken` |
| Graph version (e.g. `v21.0`) | `Meta:GraphApiVersion` |
| Public callback URL | `<tunnel>/api/webhooks/whatsapp`, subscribed to the **messages** field |

The callback URL has to be reachable from the internet, so local development needs a tunnel; Meta also
offers a tunnel of its own for callbacks. Whichever is used, register the same URL for the verification
handshake and for deliveries. The README has the `ngrok` version.

Steps 1–2 and Business Verification are the parts that take time and are not code, which is why phase 4
is otherwise complete: everything that can be verified without a live number has been.

## 14. Rules for the Coding Agent

1. Work **phase by phase**. Finish and test a phase before starting the next. After each phase, summarize what was done and what's next.
2. Follow the dependency rule strictly: Domain has no dependencies; Application depends on Domain only; Infrastructure implements Application interfaces.
3. Business failures return `Result`, not exceptions. Exceptions are for unexpected errors.
4. Never hardcode company names, tokens, or URLs. Everything via configuration.
5. Every conversation-mutating operation must respect `RowVersion` concurrency.
6. Webhook handlers must be idempotent and fast; no heavy work before returning 200.
7. Do not invent Meta payload formats or endpoint paths from memory: **consult current Meta documentation** and keep sample payloads as test fixtures. If something is ambiguous, ask instead of guessing.
8. Write tests alongside code (see section 11). Keep commits small and meaningful.
9. If a requirement here conflicts with a technical reality, stop and explain the trade-off before deviating.
10. Do not build Phase 7+ (Angular and beyond) until the developer explicitly says to start it.