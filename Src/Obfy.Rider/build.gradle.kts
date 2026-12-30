import groovy.json.JsonSlurper

plugins {
    id("java")
    id("org.jetbrains.kotlin.jvm") version "2.0.21"
    id("org.jetbrains.intellij.platform") version "2.2.1"
}

val resolvedPluginVersion = providers
    .fileContents(layout.projectDirectory.file("../../version.json"))
    .asText
    .map { text ->
        @Suppress("UNCHECKED_CAST")
        val map = JsonSlurper().parseText(text) as Map<String, Any>
        "${map["major"]}.${map["minor"]}.${map["patch"]}"
    }
    .orElse(providers.gradleProperty("pluginVersion"))

group = providers.gradleProperty("pluginGroup").get()
version = resolvedPluginVersion.get()

repositories {
    mavenCentral()
    intellijPlatform {
        defaultRepositories()
    }
}

dependencies {
    intellijPlatform {
        rider(providers.gradleProperty("platformVersion").get())

        pluginVerifier()
        zipSigner()
    }

    implementation("com.google.code.gson:gson:2.10.1")

    testImplementation(kotlin("test"))
}

kotlin {
    jvmToolchain(21)
}

intellijPlatform {
    pluginConfiguration {
        id = "com.obfy.rider"
        name = "Obfy"
        version = resolvedPluginVersion
        description = """
            Obfuscate .NET assemblies directly from JetBrains Rider.

            Features:
            <ul>
                <li>Right-click any C#, VB.NET, or F# project to obfuscate</li>
                <li>Deterministic reproducible builds (--reproducible / --seed)</li>
                <li>Pre-flight reflection risk and framework auto-detection analysis (obfy analyze)</li>
                <li>Framework auto-detection and InternalsVisibleTo preservation (COMP-01–07)</li>
                <li>Configure post-build automatic obfuscation</li>
                <li>Choose from preset levels: Minimal, Standard, Aggressive, or Custom</li>
                <li>Real-time output logging in the Obfy tool window</li>
            </ul>
        """.trimIndent()

        ideaVersion {
            sinceBuild = providers.gradleProperty("pluginSinceBuild")
            val configuredUntilBuild = providers.gradleProperty("pluginUntilBuild").orNull?.trim().orEmpty()
            untilBuild = if (configuredUntilBuild.isNotEmpty()) {
                provider { configuredUntilBuild }
            } else {
                provider { null }
            }
        }

        vendor {
            name = "Obfy"
            url = "https://github.com/mortenbrudvik/Obfy"
        }
    }

    signing {
        // Configure signing for marketplace publishing
        // certificateChain = providers.fileContents(layout.projectDirectory.file("chain.crt"))
        // privateKey = providers.fileContents(layout.projectDirectory.file("private.pem"))
        // password = providers.environmentVariable("PRIVATE_KEY_PASSWORD")
    }

    publishing {
        // token = providers.environmentVariable("PUBLISH_TOKEN")
    }
}

tasks {
    runIde {
        jvmArgs("-Xmx2g")
    }

    test {
        useJUnitPlatform()
    }
}
