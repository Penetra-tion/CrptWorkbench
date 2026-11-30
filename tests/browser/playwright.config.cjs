const { randomUUID } = require('node:crypto');
const path = require('node:path');
const { defineConfig } = require('@playwright/test');

const baseURL = 'http://127.0.0.1:5189';
const serverCommand = process.env.WORKBENCH_BROWSER_DLL
  ? `dotnet "${process.env.WORKBENCH_BROWSER_DLL}" --contentRoot "${path.resolve(__dirname, '../../src/CrptWorkbench.Web')}"`
  : 'dotnet run --project src/CrptWorkbench.Web/CrptWorkbench.Web.csproj --no-build --no-launch-profile --';

module.exports = defineConfig({
  testDir: '.',
  timeout: 45_000,
  expect: { timeout: 15_000 },
  outputDir: 'TestResults',
  use: {
    baseURL,
    channel: process.env.PLAYWRIGHT_CHROMIUM_CHANNEL || undefined,
    trace: 'retain-on-failure',
  },
  webServer: {
    cwd: path.resolve(__dirname, '../..'),
    command: serverCommand + ' --urls ' +
      baseURL + ' --Crpt:Mode=Mock',
    url: baseURL + '/health/live',
    reuseExistingServer: false,
    env: {
      DOTNET_ENVIRONMENT: 'Development',
      ASPNETCORE_ENVIRONMENT: 'Development',
      Crpt__DataDirectory: path.join(__dirname, 'App_Data', randomUUID()),
    },
  },
});
