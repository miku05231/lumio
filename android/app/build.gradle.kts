import java.util.Properties

plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
    id("org.jetbrains.kotlin.plugin.compose")
    id("io.github.takahirom.roborazzi")
}

// Local release signing: android/signing.properties (git-ignored) with storeFile, storePassword, keyAlias, keyPassword.
val signing = Properties().apply {
    val file = rootProject.file("signing.properties")
    if (file.exists()) file.inputStream().use { load(it) }
}
val hasReleaseKey = signing.getProperty("storeFile") != null

android {
    namespace = "app.lumio.cast"
    compileSdk = 35

    defaultConfig {
        applicationId = "app.lumio.cast"
        minSdk = 29
        targetSdk = 35
        versionCode = 130
        versionName = "1.3.0"
        resourceConfigurations += "zh-rCN"
    }

    signingConfigs {
        if (hasReleaseKey) create("release") {
            storeFile = rootProject.file(signing.getProperty("storeFile"))
            storePassword = signing.getProperty("storePassword")
            keyAlias = signing.getProperty("keyAlias")
            keyPassword = signing.getProperty("keyPassword")
        }
    }

    buildTypes {
        release {
            isMinifyEnabled = true
            isShrinkResources = true
            proguardFiles(getDefaultProguardFile("proguard-android-optimize.txt"), "proguard-rules.pro")
            if (hasReleaseKey) {
                signingConfig = signingConfigs.getByName("release")
            } else {
                // FALLBACK, NOT FOR DISTRIBUTION: without signing.properties the build is signed with the
                // machine's debug key and carries "-debugkey" in its version name.
                signingConfig = signingConfigs.getByName("debug")
                versionNameSuffix = "-debugkey"
            }
        }
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
    kotlinOptions { jvmTarget = "17" }
    buildFeatures { compose = true }
    packaging { resources.excludes += setOf("/META-INF/{AL2.0,LGPL2.1}", "DebugProbesKt.bin", "META-INF/*.version", "kotlin/**") }

    testOptions {
        unitTests {
            isIncludeAndroidResources = true
            all {
                it.maxHeapSize = "3g"
                it.systemProperty("robolectric.graphicsMode", "NATIVE")
                it.systemProperty("robolectric.pixelCopyRenderMode", "hardware")
                it.systemProperty("lumio.screens", rootProject.file("../design/screens/android").absolutePath)
                it.systemProperty("roborazzi.test.record", "true")
                it.testLogging { events("failed"); exceptionFormat = org.gradle.api.tasks.testing.logging.TestExceptionFormat.FULL }
            }
        }
    }
    lint {
        abortOnError = true
        warningsAsErrors = false
    }
}

dependencies {
    implementation(project(":core"))
    implementation(platform("androidx.compose:compose-bom:2024.12.01"))
    implementation("androidx.core:core-ktx:1.15.0")
    implementation("androidx.activity:activity-compose:1.9.3")
    implementation("androidx.compose.ui:ui")
    implementation("androidx.compose.foundation:foundation")
    implementation("androidx.compose.animation:animation")
    implementation("androidx.compose.material3:material3")
    implementation("androidx.compose.material:material-icons-extended")
    implementation("androidx.lifecycle:lifecycle-runtime-compose:2.8.7")

    testImplementation("junit:junit:4.13.2")
    testImplementation("org.robolectric:robolectric:4.14.1")
    testImplementation("androidx.compose.ui:ui-test-junit4")
    testImplementation("io.github.takahirom.roborazzi:roborazzi:1.39.0")
    testImplementation("io.github.takahirom.roborazzi:roborazzi-compose:1.39.0")
    debugImplementation("androidx.compose.ui:ui-test-manifest")
}

// The offline cache carries collection 1.4.2/1.4.4 but not the 1.4.0 that the
// androidTest lint model otherwise resolves transitively. Keep one available patch version.
configurations.configureEach {
    resolutionStrategy {
        force(
            "androidx.collection:collection:1.4.4",
            "androidx.collection:collection-jvm:1.4.4",
            "androidx.collection:collection-ktx:1.4.4",
        )
    }
}
