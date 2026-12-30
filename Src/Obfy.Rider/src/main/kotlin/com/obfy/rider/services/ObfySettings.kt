package com.obfy.rider.services

import com.google.gson.JsonElement
import com.google.gson.JsonObject
import com.google.gson.JsonParser

/**
 * Obfuscation level presets
 */
enum class ObfuscationLevel {
    Minimal,
    Standard,
    Aggressive,
    Custom
}

/**
 * Obfuscation settings model (mirrors VS2022 extension & Obfy.Core 2.1.0 schema)
 */
data class ObfySettings(
    var level: ObfuscationLevel = ObfuscationLevel.Standard,
    var postBuildEnabled: Boolean = false,
    var stringEncryption: Boolean = true,
    var symbolRenaming: Boolean = true,
    var controlFlow: Boolean = false,
    var antiDebug: Boolean = false,
    var antiDump: Boolean = false,
    var referenceProxy: Boolean = false,
    var antiTamper: Boolean = false,
    var antiDecompiler: Boolean = false,
    var constantEncryption: Boolean = false,
    var resourceEncryption: Boolean = false,
    var methodEncryption: Boolean = false,
    var proxyExternalCalls: Boolean = false,
    var reproducible: Boolean = false,
    var seed: String? = null,
    var autoDetectFrameworks: Boolean = true,
    var preserveInternalsVisibleTo: Boolean = true
) {
    /**
     * Serialize to Core nested obfy.json so the CLI can deserialize Obfy.Core.Models.ObfySettings.
     * When [existingJson] is present, unknown Core keys are kept.
     */
    fun toJson(existingJson: String? = null): String {
        val root = parseObject(existingJson) ?: JsonObject()
        root.addProperty("level", level.name.lowercase())
        root.addProperty("postBuildEnabled", postBuildEnabled)
        root.addProperty("reproducible", reproducible)
        val trimmedSeed = seed?.trim()?.takeIf { it.isNotEmpty() }
        if (trimmedSeed != null) {
            root.addProperty("seed", trimmedSeed)
        } else {
            root.remove("seed")
        }

        setEnabled(root, "stringEncryption", stringEncryption)
        setEnabled(root, "controlFlow", controlFlow)
        setEnabled(root, "constantEncryption", constantEncryption)
        setEnabled(root, "resourceEncryption", resourceEncryption)

        val renaming = root.get("symbolRenaming")?.takeIf { it.isJsonObject }?.asJsonObject ?: JsonObject()
        renaming.addProperty("enabled", symbolRenaming)
        renaming.addProperty("autoDetectFrameworks", autoDetectFrameworks)
        renaming.addProperty("preserveInternalsVisibleTo", preserveInternalsVisibleTo)
        root.add("symbolRenaming", renaming)

        val protection = root.get("protection")?.takeIf { it.isJsonObject }?.asJsonObject ?: JsonObject()
        protection.addProperty("antiDebug", antiDebug)
        protection.addProperty("antiDump", antiDump)
        protection.addProperty("referenceProxy", referenceProxy)
        protection.addProperty("methodEncryption", methodEncryption)
        protection.addProperty("proxyExternalCalls", proxyExternalCalls)
        setEnabled(protection, "antiTamper", antiTamper)
        setEnabled(protection, "antiDecompiler", antiDecompiler)
        root.add("protection", protection)

        return com.google.gson.GsonBuilder().setPrettyPrinting().create().toJson(root)
    }

    companion object {
        /**
         * Create default settings
         */
        fun default(): ObfySettings = forLevel(ObfuscationLevel.Standard)

        /**
         * Create settings for a specific level preset
         */
        fun forLevel(level: ObfuscationLevel): ObfySettings = when (level) {
            ObfuscationLevel.Minimal -> ObfySettings(
                level = level,
                stringEncryption = false,
                symbolRenaming = true,
                controlFlow = false,
                antiDebug = false,
                antiDump = false,
                referenceProxy = false,
                antiTamper = false,
                antiDecompiler = false,
                constantEncryption = false,
                resourceEncryption = false,
                methodEncryption = false,
                proxyExternalCalls = false
            )
            ObfuscationLevel.Standard -> ObfySettings(
                level = level,
                stringEncryption = true,
                symbolRenaming = true,
                controlFlow = false,
                antiDebug = false,
                antiDump = false,
                referenceProxy = false,
                antiTamper = false,
                antiDecompiler = false,
                constantEncryption = false,
                resourceEncryption = false,
                methodEncryption = false,
                proxyExternalCalls = false
            )
            ObfuscationLevel.Aggressive -> ObfySettings(
                level = level,
                stringEncryption = true,
                symbolRenaming = true,
                controlFlow = true,
                antiDebug = true,
                antiDump = true,
                referenceProxy = true,
                antiTamper = true,
                antiDecompiler = true,
                constantEncryption = true,
                resourceEncryption = true,
                methodEncryption = true,
                proxyExternalCalls = false
            )
            ObfuscationLevel.Custom -> ObfySettings(level = level)
        }

        /**
         * Load Core nested JSON or legacy flat JSON.
         */
        fun fromJson(json: String): ObfySettings {
            val root = JsonParser.parseString(json).asJsonObject
            val settings = ObfySettings()

            parseLevel(root)?.let { settings.level = it }
            settings.postBuildEnabled = root.bool("postBuildEnabled", settings.postBuildEnabled)
            settings.reproducible = root.bool("reproducible", settings.reproducible)
            settings.seed = root.str("seed")?.trim()?.takeIf { it.isNotEmpty() }
            settings.stringEncryption = root.enabled("stringEncryption", settings.stringEncryption)
            settings.symbolRenaming = root.enabled("symbolRenaming", settings.symbolRenaming)
            settings.controlFlow = root.enabled("controlFlow", settings.controlFlow)
            settings.constantEncryption = root.enabled("constantEncryption", settings.constantEncryption)
            settings.resourceEncryption = root.enabled("resourceEncryption", settings.resourceEncryption)

            val renaming = root.getIgnoreCase("symbolRenaming")
            if (renaming != null && renaming.isJsonObject) {
                val r = renaming.asJsonObject
                settings.autoDetectFrameworks = r.bool("autoDetectFrameworks", settings.autoDetectFrameworks)
                settings.preserveInternalsVisibleTo = r.bool("preserveInternalsVisibleTo", settings.preserveInternalsVisibleTo)
            }

            val protection = root.getIgnoreCase("protection")
            if (protection != null && protection.isJsonObject) {
                val p = protection.asJsonObject
                settings.antiDebug = p.bool("antiDebug", settings.antiDebug)
                settings.antiDump = p.bool("antiDump", settings.antiDump)
                settings.referenceProxy = p.bool("referenceProxy", settings.referenceProxy)
                settings.antiTamper = p.enabled("antiTamper", settings.antiTamper)
                settings.antiDecompiler = p.enabled("antiDecompiler", settings.antiDecompiler)
                settings.methodEncryption = p.bool("methodEncryption", settings.methodEncryption)
                settings.proxyExternalCalls = p.bool("proxyExternalCalls", settings.proxyExternalCalls)
            } else {
                settings.antiDebug = root.bool("antiDebug", settings.antiDebug)
                settings.antiDump = root.bool("antiDump", settings.antiDump)
                settings.referenceProxy = root.bool("referenceProxy", settings.referenceProxy)
                settings.antiTamper = root.enabled("antiTamper", settings.antiTamper)
                settings.antiDecompiler = root.enabled("antiDecompiler", settings.antiDecompiler)
                settings.methodEncryption = root.bool("methodEncryption", settings.methodEncryption)
                settings.proxyExternalCalls = root.bool("proxyExternalCalls", settings.proxyExternalCalls)
            }

            return settings
        }

        private fun parseLevel(root: JsonObject): ObfuscationLevel? {
            val el = root.getIgnoreCase("level") ?: return null
            if (el.isJsonNull) return null
            if (el.isJsonPrimitive) {
                val primitive = el.asJsonPrimitive
                if (primitive.isString) {
                    return ObfuscationLevel.entries.firstOrNull { it.name.equals(primitive.asString, ignoreCase = true) }
                }
                if (primitive.isNumber) {
                    val n = primitive.asInt
                    return ObfuscationLevel.entries.getOrNull(n)
                }
            }
            return null
        }

        fun patchPostBuildEnabled(existingJson: String, enabled: Boolean): String {
            val root = parseObject(existingJson) ?: JsonObject()
            root.addProperty("postBuildEnabled", enabled)
            return com.google.gson.GsonBuilder().setPrettyPrinting().create().toJson(root)
        }

        private fun parseObject(json: String?): JsonObject? {
            if (json.isNullOrBlank()) return null
            return try {
                JsonParser.parseString(json).takeIf { it.isJsonObject }?.asJsonObject
            } catch (_: Exception) {
                JsonObject()
            }
        }

        private fun setEnabled(parent: JsonObject, name: String, enabled: Boolean) {
            val existing = parent.get(name)
            if (existing != null && existing.isJsonObject) {
                existing.asJsonObject.addProperty("enabled", enabled)
            } else {
                parent.add(name, enabledObject(enabled))
            }
        }

        private fun enabledObject(enabled: Boolean): JsonObject =
            JsonObject().apply { addProperty("enabled", enabled) }

        private fun JsonObject.bool(name: String, default: Boolean): Boolean {
            val el = getIgnoreCase(name) ?: return default
            return el.asBoolOrNull() ?: default
        }

        private fun JsonObject.str(name: String): String? {
            val el = getIgnoreCase(name) ?: return null
            if (!el.isJsonPrimitive) return null
            val primitive = el.asJsonPrimitive
            return if (primitive.isString) primitive.asString else null
        }

        private fun JsonObject.enabled(name: String, default: Boolean): Boolean {
            val el = getIgnoreCase(name) ?: return default
            el.asBoolOrNull()?.let { return it }
            if (el.isJsonObject) {
                return el.asJsonObject.bool("enabled", default)
            }
            return default
        }

        private fun JsonObject.getIgnoreCase(name: String): JsonElement? {
            if (has(name)) return get(name)
            entrySet().forEach { (key, value) ->
                if (key.equals(name, ignoreCase = true)) return value
            }
            return null
        }

        private fun JsonElement.asBoolOrNull(): Boolean? {
            if (!isJsonPrimitive) return null
            val primitive = asJsonPrimitive
            return if (primitive.isBoolean) primitive.asBoolean else null
        }
    }
}

/**
 * Result of an obfuscation operation
 */
data class ObfuscationResult(
    val success: Boolean,
    val errorMessage: String? = null,
    val outputPath: String? = null,
    val statistics: ObfuscationStatistics = ObfuscationStatistics(),
    val elapsedTimeMs: Long = 0
) {
    companion object {
        fun failure(message: String): ObfuscationResult = ObfuscationResult(
            success = false,
            errorMessage = message
        )
    }
}

/**
 * Statistics from obfuscation
 */
data class ObfuscationStatistics(
    val totalTransformations: Int = 0,
    val stringsEncrypted: Int = 0,
    val symbolsRenamed: Int = 0
)

/**
 * Summary counts parsed from `obfy analyze` text output.
 */
data class AnalyzeSummary(
    val highRiskCount: Int = 0,
    val mediumRiskCount: Int = 0,
    val infoRiskCount: Int = 0,
    val detectedFrameworkCount: Int = 0
) {
    val totalRiskCount: Int get() = highRiskCount + mediumRiskCount + infoRiskCount
}

/**
 * Result of a pre-flight reflection risk analysis (`obfy analyze`).
 */
data class AnalyzeResult(
    val success: Boolean,
    val errorMessage: String? = null,
    val output: String = "",
    val summary: AnalyzeSummary = AnalyzeSummary(),
    val elapsedTimeMs: Long = 0
) {
    companion object {
        fun failure(message: String): AnalyzeResult = AnalyzeResult(
            success = false,
            errorMessage = message
        )
    }
}
