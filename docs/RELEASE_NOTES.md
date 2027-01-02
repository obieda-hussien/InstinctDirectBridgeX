# Release notes - v1.21.35

Published 2027-01-02 as tag `v1.21.35`, cut from `main`. Supersedes v1.21.34, which stays published as it was.

## What this one is for

The second run of the end-to-end job got past the compiler flags and failed on the SDK's own sources, every kotlinx
import unresolved. A classpath that was not passed and a jar that is really an error page look identical from that
error, so this version checks the jars before it uses them: each one is printed with its size, and anything under 20 KB
stops the job with the file named. The classpath is printed too, and quoted where it is passed.

The conversation itself is unchanged. The run that proves it is named in the report that carries this version.
