package com.obfy.rider.actions

import com.intellij.notification.NotificationGroupManager
import com.intellij.notification.NotificationType
import com.intellij.openapi.actionSystem.ActionUpdateThread
import com.intellij.openapi.actionSystem.AnAction
import com.intellij.openapi.actionSystem.AnActionEvent
import com.intellij.openapi.actionSystem.CommonDataKeys
import com.intellij.openapi.components.service
import com.intellij.openapi.progress.ProgressIndicator
import com.intellij.openapi.progress.ProgressManager
import com.intellij.openapi.progress.Task
import com.intellij.openapi.project.Project
import com.obfy.rider.services.AssemblyLocator
import com.obfy.rider.services.ObfuscationService
import com.obfy.rider.services.OutputService
import com.obfy.rider.settings.ObfySettingsState
import java.io.File

/**
 * Action that runs pre-flight framework auto-detection and reflection/serialization
 * compatibility risk analysis (`obfy analyze <target>`) and streams findings into
 * the Obfy tool window.
 */
class AnalyzeRisksAction : AnAction() {

    override fun getActionUpdateThread(): ActionUpdateThread = ActionUpdateThread.BGT

    override fun actionPerformed(e: AnActionEvent) {
        val project = e.project ?: return
        val virtualFile = e.getData(CommonDataKeys.VIRTUAL_FILE) ?: return

        val projectDir = AssemblyLocator.findProjectDirectory(virtualFile) ?: run {
            showNotification(project, "Could not determine project directory", NotificationType.ERROR)
            return
        }

        val projectName = AssemblyLocator.findProjectName(projectDir)

        val outputService = project.service<OutputService>()
        val obfuscationService = service<ObfuscationService>()
        val globalSettings = ObfySettingsState.getInstance()

        if (globalSettings.showOutputWindow) {
            outputService.activate()
        }

        outputService.clear()
        outputService.info("Starting reflection risk analysis for project: $projectName")

        ProgressManager.getInstance().run(object : Task.Backgroundable(
            project,
            "Analyzing reflection risks for $projectName...",
            true
        ) {
            override fun run(indicator: ProgressIndicator) {
                indicator.isIndeterminate = false
                indicator.fraction = 0.2
                indicator.text = "Finding output assembly..."

                // Prefer Release when available, but fall back to Debug so developers can run pre-flight scans anytime.
                val assemblyPath = AssemblyLocator.findOutputAssembly(projectDir, releaseOnly = true)
                    ?: AssemblyLocator.findOutputAssembly(projectDir, releaseOnly = false)

                if (assemblyPath == null) {
                    outputService.error("Output assembly not found. Build the project first.")
                    showNotification(
                        project,
                        "Output assembly not found. Please build the project first.",
                        NotificationType.ERROR
                    )
                    return
                }

                outputService.info("Target: $assemblyPath")

                indicator.fraction = 0.4
                indicator.text = "Running obfy analyze..."

                val configFile = File(projectDir.path, "obfy.json")
                val result = obfuscationService.analyze(
                    targetPath = assemblyPath,
                    outputService = outputService,
                    configPath = configFile.takeIf { it.exists() }?.absolutePath
                )

                indicator.fraction = 1.0

                if (result.success) {
                    val summary = result.summary
                    val summaryLine =
                        "Analysis complete (${result.elapsedTimeMs}ms): " +
                            "${summary.detectedFrameworkCount} framework(s) detected, " +
                            "${summary.highRiskCount} high, ${summary.mediumRiskCount} medium, ${summary.infoRiskCount} info risk(s)."
                    if (summary.highRiskCount > 0 || summary.mediumRiskCount > 0) {
                        outputService.warning(summaryLine)
                        showNotification(project, summaryLine, NotificationType.WARNING)
                    } else {
                        outputService.success(summaryLine)
                        showNotification(project, summaryLine, NotificationType.INFORMATION)
                    }
                } else {
                    outputService.error("Reflection risk analysis failed: ${result.errorMessage}")
                    showNotification(
                        project,
                        "Reflection risk analysis failed: ${result.errorMessage}",
                        NotificationType.ERROR
                    )
                }
            }
        })
    }

    override fun update(e: AnActionEvent) {
        val virtualFile = e.getData(CommonDataKeys.VIRTUAL_FILE)
        e.presentation.isEnabledAndVisible = virtualFile != null && AssemblyLocator.findProjectDirectory(virtualFile) != null
    }

    private fun showNotification(project: Project, message: String, type: NotificationType) {
        NotificationGroupManager.getInstance()
            .getNotificationGroup("Obfy Notifications")
            .createNotification("Obfy", message, type)
            .notify(project)
    }
}
