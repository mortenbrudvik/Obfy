package com.obfy.rider.actions

/**
 * Action that obfuscates the selected project's output assembly with deterministic
 * reproducible builds enabled (`--reproducible`).
 */
class ObfuscateReproducibleAction : ObfuscateAction(forceReproducible = true)
