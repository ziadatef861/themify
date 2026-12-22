#pragma once
#include "util.h"
#include <vector>

// On-disk state under dataDir(): recovery/journal.json and backups/<id>.json.
namespace themify::store {

// Journal: {sessionId, mode, deadlineUnix (0 = none), entries:[{key, snapshot}]}.
json loadJournal(); // null when there is none
void saveJournal(const json& journal);
void clearJournal();
// Restores entries (newest first), skipping keys already in their snapshot state
// → {restored, failed, remaining: entries that failed}.
json restoreEntries(const json& entries);
// One restore pass over a journal under the cross-process journal lock. Clears the journal when everything
// was restored; otherwise rewrites it with only the failed entries ({retry: true, attempts, deadlineUnix})
// so the watchdog retries them, up to 3 times with backoff, then logs them to logs\recovery.log and clears it.
json revertJournal(const json& journal);
// revertJournal on the pending journal; null if there is none.
json finishJournal();
// revertJournal on a pending retry journal once it is due (or at once with force); null if nothing ran.
json retryJournal(bool force);

constexpr const char* kBaselineId = "baseline";
std::string createSnapshot(const std::string& id, const std::string& label);
void ensureBaseline(); // first run: "Baseline (before Themify)"
json listSnapshots();
// components: empty = all; "mods" selects the hosted-mod settings → {restored, failed}.
json restoreSnapshot(const std::string& id, const std::vector<std::string>& components);

} // namespace themify::store
