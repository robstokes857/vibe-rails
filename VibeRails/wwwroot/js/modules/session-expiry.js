import { isStudio } from './project-picker.js';
import { showAppToast } from './toast-service.js';

let studioNoticeShown = false;

/** Shared 401 handling for dashboard requests, streams and downloads. */
export function sessionExpiredError(baseUrl) {
    if (isStudio()) {
        // Only a new project window gets a fresh, single-use bootstrap URL. Background
        // refreshes can fail together and some deliberately suppress request errors.
        const instruction = 'Close and reopen this project in VibeStudio.';
        if (!studioNoticeShown) {
            showAppToast('Session expired', instruction, 'error', { requireDismiss: true });
            studioNoticeShown = true;
        }
        return new Error(`Session expired. ${instruction}`);
    }
    if (window.__viberails_VSCODE__) {
        return new Error('Session expired. Close and reopen the VibeRails panel to re-authenticate.');
    }
    window.location.href = (baseUrl || '') + '/auth/bootstrap';
    return new Error('Unauthorized');
}
