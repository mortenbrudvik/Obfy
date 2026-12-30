package com.obfy.rider.actions

import com.intellij.openapi.actionSystem.ActionUpdateThread
import com.intellij.openapi.actionSystem.AnAction
import com.intellij.openapi.actionSystem.AnActionEvent
import com.intellij.openapi.actionSystem.CommonDataKeys
import com.intellij.openapi.components.service
import com.obfy.rider.services.AssemblyLocator
import com.obfy.rider.services.ProjectSettingsService
import com.obfy.rider.ui.SettingsDialog

/**
 * Action that opens the project settings dialog.
 * Equivalent to VS2022's OpenSettingsCommand.cs
 */
class OpenSettingsAction : AnAction() {

    override fun getActionUpdateThread(): ActionUpdateThread = ActionUpdateThread.BGT

    override fun actionPerformed(e: AnActionEvent) {
        val project = e.project ?: return
        val virtualFile = e.getData(CommonDataKeys.VIRTUAL_FILE) ?: return

        val projectDir = AssemblyLocator.findProjectDirectory(virtualFile) ?: return
        val projectName = AssemblyLocator.findProjectName(projectDir)

        val settingsService = project.service<ProjectSettingsService>()

        // Load current settings or use defaults
        val settings = settingsService.loadSettings(projectDir)

        // Show settings dialog
        val dialog = SettingsDialog(project, projectName, settings)

        if (dialog.showAndGet()) {
            // Save settings on OK
            val newSettings = dialog.getSettings()
            settingsService.saveSettings(projectDir, newSettings)
        }
    }

    override fun update(e: AnActionEvent) {
        val virtualFile = e.getData(CommonDataKeys.VIRTUAL_FILE)
        e.presentation.isEnabledAndVisible = virtualFile != null && AssemblyLocator.findProjectDirectory(virtualFile) != null
    }
}
