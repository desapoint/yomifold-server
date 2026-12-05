buildscript {
    repositories { mavenCentral() }
    dependencies { classpath("org.jetbrains.kotlin:kotlin-gradle-plugin:2.5.0") }
}

plugins {
    id("com.android.application") version "9.5.3"
}

android {
    namespace = "eu.kanade.tachiyomi.extension.all.yomiserver"
    compileSdk {
        version = release(37) { minorApiLevel = 2 }
    }

    defaultConfig {
        applicationId = namespace
        minSdk = 26
        targetSdk = 35
        versionCode = 4
        versionName = "1.6.4"
    }

    val signingFile = providers.environmentVariable("MIHON_EXTENSION_KEYSTORE").orNull
    if (signingFile != null) {
        signingConfigs.create("extensionRelease") {
            storeFile = file(signingFile)
            storePassword = providers.environmentVariable("MIHON_EXTENSION_KEYSTORE_PASSWORD").get()
            keyAlias = providers.environmentVariable("MIHON_EXTENSION_KEY_ALIAS").get()
            keyPassword = providers.environmentVariable("MIHON_EXTENSION_KEY_PASSWORD").get()
        }
        buildTypes.named("release") { signingConfig = signingConfigs.getByName("extensionRelease") }
    }
}

dependencies {
    val apiJar = providers.gradleProperty("mihonApiJar").orNull
    compileOnly(if (apiJar != null) files(apiJar) else "com.github.keiyoushi:extensions-lib:42255ee5fa")
    compileOnly("com.squareup.okhttp3:okhttp:5.4.0")
    compileOnly("uy.kohesive.injekt:injekt-core:1.16.1")
    compileOnly("org.jetbrains.kotlin:kotlin-stdlib:2.5.0")
}
