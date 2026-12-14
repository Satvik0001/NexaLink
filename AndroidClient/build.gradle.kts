plugins {
    id("com.android.application") version "8.9.1" apply false
    id("org.jetbrains.kotlin.android") version "2.1.20" apply false
    id("org.jetbrains.kotlin.plugin.compose") version "2.1.20" apply false
}

// Keep Gradle build intermediates out of OneDrive when cloned inside OneDrive to prevent Windows zip-cache file locking
if (rootDir.absolutePath.contains("OneDrive", ignoreCase = true)) {
    allprojects {
        layout.buildDirectory.set(
            file("${System.getProperty("java.io.tmpdir")}/NexaLinkAndroidBuild/${project.name}")
        )
    }
}
