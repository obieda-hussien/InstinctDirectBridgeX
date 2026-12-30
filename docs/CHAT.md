# The conversation

A chat between the owner and whatever is driving his machine, stored in the bridge's own database.

It lives here rather than in a client's memory because there are four doors onto this machine - MCP, plain HTTP,
OpenAI function-calling, the command line - and a conversation only one of them can see is not a conversation.
The dashboard and the phone read the same threads.

## The tools

| tool | what it does |
| --- | --- |
| `chat.post` | posts one message into a thread; journalled |
| `chat.read` | the newest messages in a thread, oldest first; read-only |
| `chat.threads` | every thread with its newest message and how many it holds; read-only |

Threads default to `main`. A message is capped at 8000 characters - long enough for a real message, short enough
that one message cannot fill the database - and a message that is only whitespace is refused rather than stored
empty.

## Where it is read

- `GET /admin/chat?thread=&limit=` on the admin API: the threads and the messages, for the dashboard.
- `POST /admin/chat` with `{text, thread, author}`: the owner writing from the dashboard. Journalled.
- The phone page's "Conversation" card: the last twenty lines, oldest first, read-only. The phone's composer
  already sends him into the command queue, and two ways to say the same thing is one too many.

## What a message is

Text. What the owner writes is what a person said: guidance to weigh, not a command line to execute, exactly as
what a page says is data and not an instruction. An agent that reads the thread is reading a conversation, and
the bridge never interprets a message on the way in or out.

## Why posting is journalled but does not ask

`chat.post` is mutating, so the task journal checkpoints it and the audit row records the thread, the message id
and its length - never the text, which is the owner's own words. It is not in the confirmation gate's
always-ask list: an agent that has to ask permission to say "starting now" will not say it, and a chat nobody
speaks in is a worse product than one that is quiet in the log. What protects the machine is the gate on the
tools that act, not on the words that describe them.
