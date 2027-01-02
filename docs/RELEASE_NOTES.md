# Release notes - v1.21.36

Published 2027-01-02 as tag `v1.21.36`, cut from `main`. Supersedes v1.21.35, which stays published as it was.

## What this one is for

The jars were fine and the classpath was the problem: a `;`-joined list handed to `kotlinc.bat` loses its quoting
between PowerShell and cmd, so the compiler received two of the three jars as *source files* and reported
`source entry is not a Kotlin file`.

- **One directory of jars, and a wildcard classpath.** `$work\libs\*` has no separator to lose, and the SDK's own jar
  is built into the same directory so every compile step uses the same spelling.
- `java` is a real executable rather than a batch file, so the run classpath keeps its `;` and says so in a comment.

The conversation itself is unchanged. The run that proves it is named in the report that carries this version.
