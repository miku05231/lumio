plugins {
    id("org.jetbrains.kotlin.jvm")
}

java {
    sourceCompatibility = JavaVersion.VERSION_17
    targetCompatibility = JavaVersion.VERSION_17
}

kotlin {
    compilerOptions { jvmTarget.set(org.jetbrains.kotlin.gradle.dsl.JvmTarget.JVM_17) }
}

dependencies {
    // Pure Java Opus (BSD). Used on both platforms, so 10 ms packets, FEC and PLC behave the same everywhere.
    api("org.jetbrains.kotlinx:kotlinx-coroutines-core:1.7.3")
    api("io.github.jaredmdobson:concentus:1.0.2")
    testImplementation("junit:junit:4.13.2")
    // The TLS provider of Android, to test the control channel against what a phone really uses.
    testImplementation("org.conscrypt:conscrypt-openjdk-uber:2.5.2")
}

tasks.test {
    systemProperty("lumio.docs", rootProject.file("../docs").absolutePath)
    testLogging { events("failed"); exceptionFormat = org.gradle.api.tasks.testing.logging.TestExceptionFormat.FULL; showStandardStreams = true }
}
