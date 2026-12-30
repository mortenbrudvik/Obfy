package com.obfy.rider.services

import java.io.File
import java.io.IOException
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertFailsWith
import kotlin.test.assertFalse
import kotlin.test.assertTrue

class ObfyCliTest {
    @Test
    fun buildArguments_withConfigFile_passesDashC() {
        val dir = File(System.getProperty("java.io.tmpdir"), "obfy-cli-args-" + System.nanoTime())
        try {
            dir.mkdirs()
            val config = File(dir, "obfy.json").apply { writeText("{}") }
            val args = ObfyCli.buildArguments(
                File(dir, "App.dll").absolutePath,
                File(dir, "out/App.dll").absolutePath,
                config.absolutePath
            )
            assertTrue(args.contains("-c"))
            assertTrue(args.contains(config.absolutePath))
            assertFalse(args.contains("-l"))
            assertFalse(args.contains("--reproducible"))
            assertFalse(args.contains("--seed"))
            assertFalse(args.any { it.contains("anti-debug") })
        } finally {
            dir.deleteRecursively()
        }
    }

    @Test
    fun buildArguments_withReproducibleFlag_passesReproducible() {
        val args = ObfyCli.buildArguments(
            assemblyPath = "C:/app/App.dll",
            outputPath = "C:/out/App.dll",
            configPath = null,
            reproducible = true
        )
        assertEquals(listOf("C:/app/App.dll", "-o", File("C:/out/App.dll").parent, "--reproducible"), args)
    }

    @Test
    fun buildArguments_withSeed_passesReproducibleAndSeed() {
        val args = ObfyCli.buildArguments(
            assemblyPath = "C:/app/App.dll",
            outputPath = null,
            configPath = null,
            reproducible = false,
            seed = "  release-2.1.0  "
        )
        assertEquals(listOf("C:/app/App.dll", "--reproducible", "--seed", "release-2.1.0"), args)
    }

    @Test
    fun buildArguments_withBlankSeed_omitsSeedAndReproducible() {
        val args = ObfyCli.buildArguments(
            assemblyPath = "C:/app/App.dll",
            outputPath = null,
            configPath = null,
            reproducible = false,
            seed = "   "
        )
        assertEquals(listOf("C:/app/App.dll"), args)
    }

    @Test
    fun buildAnalyzeArguments_withExistingConfig_includesSubcommandAndConfig() {
        val dir = File(System.getProperty("java.io.tmpdir"), "obfy-cli-analyze-" + System.nanoTime())
        try {
            dir.mkdirs()
            val config = File(dir, "obfy.json").apply { writeText("{}") }
            val target = File(dir, "App.dll").absolutePath
            val args = ObfyCli.buildAnalyzeArguments(target, config.absolutePath)
            assertEquals(listOf("analyze", target, "-c", config.absolutePath), args)
        } finally {
            dir.deleteRecursively()
        }
    }

    @Test
    fun buildAnalyzeArguments_missingConfigAndJsonFormat_skipsConfigAndAddsFormat() {
        val args = ObfyCli.buildAnalyzeArguments(
            targetPath = "C:/app/App.dll",
            configPath = "C:/nonexistent/obfy.json",
            format = "json"
        )
        assertEquals(listOf("analyze", "C:/app/App.dll", "-f", "json"), args)
    }

    @Test
    fun isWarningLine_detectsHighAndMediumRisks() {
        assertTrue(ObfyCli.isWarningLine("  [High] Reflection @ Foo.Bar: Type.GetType(...)"))
        assertTrue(ObfyCli.isWarningLine("  [Medium] Serialization @ OrderDto: missing attribute"))
        assertTrue(ObfyCli.isWarningLine("Warning: unknown key"))
        assertFalse(ObfyCli.isWarningLine("  [Info] Framework @ AppDbContext: preserved"))
        assertFalse(ObfyCli.isWarningLine("Auto-detected frameworks: none"))
    }

    @Test
    fun parseAnalyzeSummary_countsFrameworksAndRisks() {
        val output = """
            === App.dll (42 types, 128 methods) ===
            Auto-detected frameworks (rename-only preservation):
              - EntityFrameworkCore: 3 type(s), 14 member(s) [DbContext, DbSet<T>]
              - AspNetCore: 2 type(s), 6 member(s) [ControllerBase]
            Reflection & compatibility risks (3):
              [High] Reflection @ App.PluginLoader.Load: dynamic Type.GetType -> exclude type: App.Plugins.*
              [Medium] Serialization @ App.OrderDto: JSON property name -> exclude type: App.OrderDto
              [Info] Dynamic @ App.Helper: nameof usage
        """.trimIndent()

        val summary = ObfyCli.parseAnalyzeSummary(output)
        assertEquals(2, summary.detectedFrameworkCount)
        assertEquals(1, summary.highRiskCount)
        assertEquals(1, summary.mediumRiskCount)
        assertEquals(1, summary.infoRiskCount)
        assertEquals(3, summary.totalRiskCount)
    }

    @Test
    fun parseAnalyzeSummary_noFrameworksOrRisks_returnsZeros() {
        val output = """
            === Clean.dll (5 types, 12 methods) ===
            Auto-detected frameworks: none
            Reflection & compatibility risks: none detected
        """.trimIndent()

        val summary = ObfyCli.parseAnalyzeSummary(output)
        assertEquals(0, summary.detectedFrameworkCount)
        assertEquals(0, summary.totalRiskCount)
    }

    @Test
    fun copyTempOutput_copiesSidecarsAndReplacesPrimary() {
        val root = File(System.getProperty("java.io.tmpdir"), "obfy-cli-copy-" + System.nanoTime())
        try {
            val destDir = File(root, "dest").apply { mkdirs() }
            val tempDir = File(root, "temp").apply { mkdirs() }
            val dest = File(destDir, "App.dll").apply { writeText("original") }
            val tempOutput = File(tempDir, "App.dll").apply { writeText("obfuscated") }
            File(tempDir, "App.launcher.exe").writeText("launcher")
            File(tempDir, "App.launcher.runtimeconfig.json").writeText("{}")

            ObfyCli.copyTempOutputToDestination(tempOutput.absolutePath, dest.absolutePath)

            assertEquals("obfuscated", dest.readText())
            assertEquals("launcher", File(destDir, "App.launcher.exe").readText())
            assertEquals("{}", File(destDir, "App.launcher.runtimeconfig.json").readText())
        } finally {
            root.deleteRecursively()
        }
    }

    @Test
    fun copyTempOutput_missingTemp_throwsAndLeavesDestination() {
        val root = File(System.getProperty("java.io.tmpdir"), "obfy-cli-miss-" + System.nanoTime())
        try {
            root.mkdirs()
            val dest = File(root, "App.dll").apply { writeText("original") }
            assertFailsWith<IOException> {
                ObfyCli.copyTempOutputToDestination(File(root, "missing/App.dll").absolutePath, dest.absolutePath)
            }
            assertEquals("original", dest.readText())
        } finally {
            root.deleteRecursively()
        }
    }
}
