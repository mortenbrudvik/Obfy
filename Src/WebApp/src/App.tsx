import { useState } from "react";
import ErrorBoundary from "./components/ErrorBoundary";
import { FIRST_GUIDE_TOPIC } from "./content/guideContent";
import FilesPage from "./features/files/FilesPage";
import GuidePage from "./features/guide/GuidePage";
import LicensingPage from "./features/licensing/LicensingPage";
import ProtectionPage from "./features/protection/ProtectionPage";
import ResultsPage from "./features/results/ResultsPage";
import Shell from "./features/shell/Shell";
import type { Screen } from "./features/shell/Sidebar";
import { AppStateProvider } from "./state/AppStateProvider";

/** The shell hosting the current screen. The in-app Guide (a quick-start) opens at its first topic from the sidebar and F1. */
export default function App() {
  const [screen, setScreen] = useState<Screen>("files");
  const [guideTopic, setGuideTopic] = useState(FIRST_GUIDE_TOPIC);

  const navigate = (next: Screen) => {
    // Opening the Guide from elsewhere starts at its first topic; asking for it while it is open leaves the reader where they are.
    if (next === "guide" && screen !== "guide") setGuideTopic(FIRST_GUIDE_TOPIC);
    setScreen(next);
  };

  return (
    <ErrorBoundary screen="root">
      <AppStateProvider>
        <Shell screen={screen} onNavigate={navigate}>
          {({ onOpenConfig, notices }) =>
            screen === "files" ? (
              <FilesPage onOpenConfig={onOpenConfig} />
            ) : screen === "protection" ? (
              <ProtectionPage onOpenConfig={onOpenConfig} notices={notices} />
            ) : screen === "results" ? (
              <ResultsPage />
            ) : screen === "licensing" ? (
              <LicensingPage />
            ) : (
              <GuidePage topic={guideTopic} onTopicChange={setGuideTopic} />
            )
          }
        </Shell>
      </AppStateProvider>
    </ErrorBoundary>
  );
}
