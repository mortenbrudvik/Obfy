package com.obfy.rider.services

import java.io.File
import java.io.IOException
import java.nio.file.AtomicMoveNotSupportedException
import java.nio.file.Files
import java.nio.file.StandardCopyOption

/**
 * CLI argv and in-place copy helpers, extracted so JVM tests can cover them without a process.
 */
object ObfyCli {

    fun buildArguments(
        assemblyPath: String,
        outputPath: String?,
        configPath: String?,
        reproducible: Boolean = false,
        seed: String? = null
    ): List<String> {
        val args = mutableListOf(assemblyPath)
        if (!outputPath.isNullOrEmpty()) {
            val outputDir = File(outputPath).parent
            if (!outputDir.isNullOrEmpty()) {
                args.add("-o")
                args.add(outputDir)
            }
        }
        if (!configPath.isNullOrEmpty() && File(configPath).exists()) {
            args.add("-c")
            args.add(configPath)
        }
        val trimmedSeed = seed?.trim()?.takeIf { it.isNotEmpty() }
        if (reproducible || trimmedSeed != null) {
            args.add("--reproducible")
        }
        if (trimmedSeed != null) {
            args.add("--seed")
            args.add(trimmedSeed)
        }
        return args
    }

    fun buildAnalyzeArguments(
        targetPath: String,
        configPath: String? = null,
        format: String? = null
    ): List<String> {
        val args = mutableListOf("analyze", targetPath)
        if (!configPath.isNullOrEmpty() && File(configPath).exists()) {
            args.add("-c")
            args.add(configPath)
        }
        val trimmedFormat = format?.trim()?.takeIf { it.isNotEmpty() }
        if (trimmedFormat != null) {
            args.add("-f")
            args.add(trimmedFormat)
        }
        return args
    }

    fun isWarningLine(line: String): Boolean {
        val trimmed = line.trimStart()
        return trimmed.startsWith("[High]", ignoreCase = true) ||
            trimmed.startsWith("[Medium]", ignoreCase = true) ||
            trimmed.startsWith("Warning:", ignoreCase = true)
    }

    fun parseAnalyzeSummary(output: String): AnalyzeSummary {
        var high = 0
        var medium = 0
        var info = 0
        var frameworks = 0
        var inFrameworksSection = false

        for (rawLine in output.lines()) {
            val trimmed = rawLine.trim()
            when {
                trimmed.startsWith("Auto-detected frameworks (") -> {
                    inFrameworksSection = true
                }
                trimmed.startsWith("Auto-detected frameworks: none", ignoreCase = true) ||
                    trimmed.startsWith("Reflection & compatibility risks", ignoreCase = true) ||
                    trimmed.startsWith("===") ||
                    trimmed.isEmpty() -> {
                    inFrameworksSection = false
                }
                inFrameworksSection && trimmed.startsWith("- ") -> {
                    frameworks++
                }
                trimmed.startsWith("[High]", ignoreCase = true) -> high++
                trimmed.startsWith("[Medium]", ignoreCase = true) -> medium++
                trimmed.startsWith("[Info]", ignoreCase = true) -> info++
            }
        }

        return AnalyzeSummary(
            highRiskCount = high,
            mediumRiskCount = medium,
            infoRiskCount = info,
            detectedFrameworkCount = frameworks
        )
    }

    fun copyTempOutputToDestination(tempOutputPath: String, destinationPath: String) {
        val tempOutput = File(tempOutputPath)
        if (!tempOutput.isFile) {
            throw IOException("CLI succeeded but the temp output was not found; original assembly was not modified.")
        }

        val dest = File(destinationPath)
        val destDir = dest.parentFile
            ?: throw IOException("Destination path has no directory: $destinationPath")
        val staging = File(destinationPath + ".obfynew")
        tempOutput.copyTo(staging, overwrite = true)
        try {
            Files.move(
                staging.toPath(),
                dest.toPath(),
                StandardCopyOption.REPLACE_EXISTING,
                StandardCopyOption.ATOMIC_MOVE
            )
        } catch (_: AtomicMoveNotSupportedException) {
            Files.move(staging.toPath(), dest.toPath(), StandardCopyOption.REPLACE_EXISTING)
        }

        val tempDir = tempOutput.parentFile ?: return
        tempDir.listFiles()?.forEach { file ->
            if (file.isFile && !file.name.equals(tempOutput.name, ignoreCase = true) &&
                !file.name.endsWith(".obfynew", ignoreCase = true)
            ) {
                file.copyTo(File(destDir, file.name), overwrite = true)
            }
        }
    }
}
