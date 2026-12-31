const { defineConfig } = require('@playwright/test');
process.env.VIBERAILS_HEADERS_STATIC = '1';

module.exports = defineConfig({
    testDir: './tests',
    testMatch: ['page-headers.spec.js', 'design-system.spec.js', 'files-git.spec.js', 'studio-projects.spec.js'],
    workers: 1,
    reporter: 'list',
    use: {
        headless: true,
        baseURL: 'http://127.0.0.1:18776',
        screenshot: 'only-on-failure',
        trace: 'retain-on-failure'
    },
    webServer: {
        command: 'node node_modules/http-server/bin/http-server ../VibeRails/wwwroot -a 127.0.0.1 -p 18776 -c-1',
        cwd: __dirname,
        url: 'http://127.0.0.1:18776',
        reuseExistingServer: false,
        timeout: 15000
    }
});
