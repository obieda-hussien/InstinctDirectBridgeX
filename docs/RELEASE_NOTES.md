# Release notes - v1.21.34

Published 2027-01-02 as tag `v1.21.34`, cut from `main`. Supersedes v1.21.33, which stays published as it was.

## What this one is for

The first run of the end-to-end job failed before it reached the conversation, and this fixes the cause.

- **PowerShell does not expand `-flag=$variable` for a native command.** It hands the string through literally, so the
  Kotlin compiler was told its serialization plugin lived at a path spelled `$serializationPlugin` and refused it. The
  flags are now built as strings first, and the file list is passed as an array rather than splatted.

Nothing else changed: the same job, the same pinned SDK commit, the same harness. The run that proves it is named in
the report that carries this version.
