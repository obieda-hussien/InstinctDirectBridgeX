plugins {
    id("org.jetbrains.kotlin.jvm") version "2.4.10"
    application
}

repositories {
    mavenCentral()
    maven { url = uri("https://jitpack.io") }
}

kotlin { jvmToolchain(17) }

dependencies {
    implementation("com.github.obieda-hussien.OmniLinkSDK:omni-link-transport:v3.0.0")
    implementation("org.jetbrains.kotlinx:kotlinx-coroutines-core:1.11.0")
    testImplementation("junit:junit:4.13.2")
    testImplementation("org.jetbrains.kotlinx:kotlinx-coroutines-test:1.11.0")
}

application { mainClass.set("bridge.omni.SidecarKt") }

// One jar the Windows build can copy next to the executable. The bridge starts it with `java -jar`.
tasks.register<Jar>("fatJar") {
    archiveBaseName.set("omni-sidecar")
    archiveClassifier.set("all")
    duplicatesStrategy = DuplicatesStrategy.EXCLUDE
    manifest { attributes["Main-Class"] = "bridge.omni.SidecarKt" }
    from(sourceSets.main.get().output)
    dependsOn(configurations.runtimeClasspath)
    from({
        configurations.runtimeClasspath.get().filter { it.name.endsWith("jar") }.map { zipTree(it) }
    })
}

tasks.test {
    testLogging { events("passed", "failed", "skipped"); showStandardStreams = true }
}
