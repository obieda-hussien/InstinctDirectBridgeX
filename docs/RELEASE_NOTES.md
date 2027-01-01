# Release notes - v1.21.30

Published 2027-01-01 as tag `v1.21.30`, cut from `main`. Supersedes v1.21.29, which stays published as it was.

## What this one is for

Chat was the last tab whose value is prose still wearing the grid. Its newest message was cut to sixty characters in a
card, which is not a conversation.

- **The conversation is the tab.** One full-width row per message, newest first: the time in small type, the author in
  bold, and the message itself wrapped underneath. A message longer than the row holds elides at the end of the fourth
  line rather than in the middle of the second.
- **The first card says what is on screen**: how many messages, how many unread, and which thread, so a reader knows
  they are looking at the newest fifty of a thread and not the whole of it.
- **An attachment is named on the row** rather than dropped: a message that carried one says how many.
- With this the window is consistent: the journal, Tasks and Chat are one column because their value is prose; Status,
  Connections, Permissions, Internet Access and Pairing & Access keep the grid because their value is values.

## Measured

- Ten messages against a bridge that returns them, one long enough to need three lines and one carrying an attachment:
  the top of the conversation with the long message readable, and the end of it landing on the oldest message with no
  pane past it.
