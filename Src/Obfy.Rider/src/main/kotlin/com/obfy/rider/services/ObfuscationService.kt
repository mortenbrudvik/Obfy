package com.obfy.rider.services

import com.intellij.openapi.components.Service
import com.intellij.openapi.diagnostic.Logger
import java.io.BufferedReader
import java.io.File
import java.io.InputStreamReader
import java.util.concurrent.TimeUnit

/**
 * Service that invokes the Obfy CLI to perform obfuscation.
 * Equivalent to VS2022's ObfuscationServiceWrapper.cs
 */
@Service(Service.Level.APP)
class ObfuscationService {

    private val logger = Logger.getInstance(ObfuscationService::class.java)
    private var cachedCliPath: String? = null

    /**
     * Obfuscate an assembly using the Obfy CLI
     */
    fun obfuscate(
        assemblyPath: String,
        outputPath: String?,
        settings: ObfySettings,
        outputService: OutputService,
        configPath: String? = null,
        reproducible: Boolean = false,
        seed: String? = null
    ): ObfuscationResult {
        val startTime = System.currentTimeMillis()

        val cliPath = findCliPath()
        if (cliPath == null) {
            val message = "Obfy CLI not found. Please ensure Obfy is installed and in PATH."
            outputService.error(message)
            return ObfuscationResult.failure(message)
        }

        val inPlace = !outputPath.isNullOrEmpty() && File(outputPath).canonicalPath == File(assemblyPath).canonicalPath
        var tempDir: File? = null
        var keepTemp = false
        val cliOutput = if (inPlace) {
            tempDir = File(System.getProperty("java.io.tmpdir"), "obfy_" + System.nanoTime())
            if (!tempDir.mkdirs() && !tempDir.isDirectory) {
                return ObfuscationResult.failure("Could not create temp directory ${tempDir.absolutePath}")
            }
            File(tempDir, File(assemblyPath).name).absolutePath
        } else {
            outputPath
        }

        val effectiveReproducible = reproducible || settings.reproducible
        val effectiveSeed = seed?.trim()?.takeIf { it.isNotEmpty() }
            ?: settings.seed?.trim()?.takeIf { it.isNotEmpty() }
        val args = ObfyCli.buildArguments(
            assemblyPath = assemblyPath,
            outputPath = cliOutput,
            configPath = configPath,
            reproducible = effectiveReproducible,
            seed = effectiveSeed
        )
        outputService.info("Executing: obfy ${args.joinToString(" ")}")

        return try {
            val result = runCli(cliPath, args, outputService)
            val elapsedTime = System.currentTimeMillis() - startTime
            if (result.success && inPlace && cliOutput != null) {
                try {
                    ObfyCli.copyTempOutputToDestination(cliOutput, assemblyPath)
                } catch (e: Exception) {
                    keepTemp = true
                    logger.error("Failed to replace in-place output; temp files kept at $tempDir", e)
                    return ObfuscationResult.failure(
                        "${e.message ?: "Failed to replace in-place output"}. Temp files kept at $tempDir"
                    )
                }
            }
            val resolvedOutput = if (result.success) (outputPath ?: assemblyPath) else result.outputPath
            result.copy(elapsedTimeMs = elapsedTime, outputPath = resolvedOutput)
        } catch (e: Exception) {
            logger.error("CLI execution failed", e)
            ObfuscationResult.failure(e.message ?: "Unknown error")
        } finally {
            if (!keepTemp && tempDir != null && !tempDir.deleteRecursively()) {
                logger.warn("Could not delete temp directory ${tempDir.absolutePath}")
            }
        }
    }

    /**
     * Run pre-flight reflection risk and framework auto-detection analysis (`obfy analyze`).
     */
    fun analyze(
        targetPath: String,
        outputService: OutputService,
        configPath: String? = null
    ): AnalyzeResult {
        val startTime = System.currentTimeMillis()

        val cliPath = findCliPath()
        if (cliPath == null) {
            val message = "Obfy CLI not found. Please ensure Obfy is installed and in PATH."
            outputService.error(message)
            return AnalyzeResult.failure(message)
        }

        val args = ObfyCli.buildAnalyzeArguments(targetPath, configPath)
        outputService.info("Executing: obfy ${args.joinToString(" ")}")

        return try {
            val outcome = runProcess(
                cliPath = cliPath,
                args = args,
                onStdoutLine = { line ->
                    if (ObfyCli.isWarningLine(line)) {
                        outputService.warning(line)
                    } else {
                        outputService.info(line)
                    }
                },
                onStderrLine = { errLine ->
                    outputService.error(errLine)
                }
            )
            val elapsedTime = System.currentTimeMillis() - startTime

            if (outcome.timedOut) {
                AnalyzeResult.failure("Process timed out")
            } else if (outcome.drainFailed) {
                AnalyzeResult.failure("Timed out draining CLI output")
            } else if (outcome.exitCode == 0) {
                AnalyzeResult(
                    success = true,
                    output = outcome.stdout,
                    summary = ObfyCli.parseAnalyzeSummary(outcome.stdout),
                    elapsedTimeMs = elapsedTime
                )
            } else {
                AnalyzeResult(
                    success = false,
                    errorMessage = outcome.stderr.trim().ifEmpty {
                        "Process exited with code ${outcome.exitCode}"
                    },
                    output = outcome.stdout,
                    elapsedTimeMs = elapsedTime
                )
            }
        } catch (e: Exception) {
            logger.error("CLI analyze execution failed", e)
            AnalyzeResult.failure(e.message ?: "Unknown error")
        }
    }

    /**
     * Find the Obfy CLI executable
     */
    private fun findCliPath(): String? {
        // Return cached path if still valid
        cachedCliPath?.let { if (File(it).exists()) return it }

        val isWindows = System.getProperty("os.name").lowercase().contains("win")
        val exeName = if (isWindows) "obfy.exe" else "obfy"
        val userHome = System.getProperty("user.home")

        // Global dotnet tool install is searched last as a fallback only.
        val possiblePaths = buildList {
            if (isWindows) {
                val programFiles = System.getenv("ProgramFiles") ?: "C:\\Program Files"
                val programFilesX86 = System.getenv("ProgramFiles(x86)")
                add("$programFiles\\Obfy\\$exeName")
                if (!programFilesX86.isNullOrBlank()) {
                    add("$programFilesX86\\Obfy\\$exeName")
                }
            } else {
                add("/usr/local/bin/$exeName")
                add("/opt/homebrew/bin/$exeName")
            }
            add(File(System.getProperty("user.dir"), exeName).absolutePath)
        }

        for (path in possiblePaths) {
            if (File(path).exists()) {
                cachedCliPath = path
                logger.info("Found Obfy CLI at: $path")
                return path
            }
        }

        val pathEnv = System.getenv("PATH")
        if (pathEnv != null) {
            for (dir in pathEnv.split(File.pathSeparator)) {
                if (dir.isBlank()) continue
                val exePath = File(dir, exeName)
                if (exePath.exists()) {
                    cachedCliPath = exePath.absolutePath
                    logger.info("Found Obfy CLI in PATH: ${exePath.absolutePath}")
                    return cachedCliPath
                }
            }
        }

        val dotnetTool = File(userHome, ".dotnet/tools/$exeName")
        if (dotnetTool.exists()) {
            cachedCliPath = dotnetTool.absolutePath
            logger.info("Found Obfy CLI at fallback dotnet tool path: ${dotnetTool.absolutePath}")
            return cachedCliPath
        }

        logger.warn("Obfy CLI not found")
        return null
    }

    private data class ProcessOutcome(
        val exitCode: Int,
        val stdout: String,
        val stderr: String,
        val timedOut: Boolean = false,
        val drainFailed: Boolean = false
    )

    private fun runProcess(
        cliPath: String,
        args: List<String>,
        onStdoutLine: (String) -> Unit,
        onStderrLine: (String) -> Unit
    ): ProcessOutcome {
        val outputBuilder = StringBuilder()
        val errorBuilder = StringBuilder()

        val processBuilder = ProcessBuilder()
            .command(listOf(cliPath) + args)
            .redirectErrorStream(false)

        val process = processBuilder.start()

        val stdoutThread = Thread {
            BufferedReader(InputStreamReader(process.inputStream)).use { reader ->
                reader.lines().forEach { line ->
                    outputBuilder.appendLine(line)
                    onStdoutLine(line)
                }
            }
        }

        val stderrThread = Thread {
            BufferedReader(InputStreamReader(process.errorStream)).use { reader ->
                reader.lines().forEach { line ->
                    errorBuilder.appendLine(line)
                    onStderrLine(line)
                }
            }
        }

        stdoutThread.start()
        stderrThread.start()

        val completed = process.waitFor(5, TimeUnit.MINUTES)
        if (!completed) {
            process.destroyForcibly()
            return ProcessOutcome(-1, outputBuilder.toString(), errorBuilder.toString(), timedOut = true)
        }

        stdoutThread.join()
        stderrThread.join()
        if (stdoutThread.isAlive || stderrThread.isAlive) {
            return ProcessOutcome(-1, outputBuilder.toString(), errorBuilder.toString(), drainFailed = true)
        }

        return ProcessOutcome(process.exitValue(), outputBuilder.toString(), errorBuilder.toString())
    }

    /**
     * Run the CLI process and capture output
     */
    private fun runCli(cliPath: String, args: List<String>, outputService: OutputService): ObfuscationResult {
        val outcome = runProcess(
            cliPath,
            args,
            onStdoutLine = { line -> outputService.info(line) },
            onStderrLine = { line -> outputService.error(line) }
        )

        if (outcome.timedOut) {
            return ObfuscationResult.failure("Process timed out")
        }
        if (outcome.drainFailed) {
            return ObfuscationResult.failure("Timed out draining CLI output")
        }

        return if (outcome.exitCode == 0) {
            ObfuscationResult(
                success = true,
                statistics = parseStatistics(outcome.stdout)
            )
        } else {
            ObfuscationResult(
                success = false,
                errorMessage = outcome.stderr.trim().ifEmpty {
                    "Process exited with code ${outcome.exitCode}"
                }
            )
        }
    }

    /**
     * Parse obfuscation statistics from CLI output
     */
    private fun parseStatistics(output: String): ObfuscationStatistics {
        var total = 0
        var strings = 0
        var symbols = 0

        for (line in output.lines()) {
            when {
                line.contains("strings encrypted", ignoreCase = true) -> {
                    strings = extractNumber(line)
                    total += strings
                }
                line.contains("symbols renamed", ignoreCase = true) -> {
                    symbols = extractNumber(line)
                    total += symbols
                }
                line.contains("transformations", ignoreCase = true) -> {
                    total = extractNumber(line)
                }
            }
        }

        return ObfuscationStatistics(total, strings, symbols)
    }

    private fun extractNumber(line: String): Int {
        val parts = line.split(":")
        return parts.getOrNull(1)?.trim()?.toIntOrNull() ?: 0
    }
}
