# Release notes - v1.21.37

Published 2027-01-02 as tag `v1.21.37`, cut from `main`. Supersedes v1.21.36, which stays published as it was.

## What this one is for

kotlinc refuses a wildcard in `-cp` - `java.nio.file.InvalidPathException: Illegal char <*>` - so the wildcard that
fixed the quoting problem created a new one. Both problems have the same way out: kotlinc's own launcher already puts
`$KOTLIN_HOME\lib\*` on the classpath, so the three kotlinx jars and the SDK's own jar are copied into that directory
and no `-cp` is passed to kotlinc at all. `java` still gets the wildcard, which it accepts.

Three runs to learn two quirks of one launcher; both are written into the job as comments so the next person does not
pay for them again. The conversation itself is unchanged, and the run that proves it is named in the report that
carries this version.
