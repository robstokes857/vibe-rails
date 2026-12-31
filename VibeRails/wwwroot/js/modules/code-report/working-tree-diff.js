/** A staged rename's original path identifies the version in HEAD. */
export async function readWorkingTreeDiff(app, { path, originalPath }, signal) {
    const query = new URLSearchParams({ path });
    if (originalPath) query.set('original', originalPath);
    const diff = await app.apiCall(`/api/v1/code-analyzer/changes/diff?${query}`, 'GET', null,
        { showLoading: false, preferErrorResponseMessage: true, signal });
    return {
        originalContent: diff.originalContent || '',
        modifiedContent: diff.modifiedContent || '',
        language: diff.language || 'plaintext',
        notice: diff.binary ? 'Binary file: no text diff.'
            : diff.truncated ? 'Large file: each side shows its first 1,000,000 characters.' : ''
    };
}
