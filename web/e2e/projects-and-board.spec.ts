import { HubConnectionBuilder, HttpTransportType } from '@microsoft/signalr';
import { expect, test, type Page, type WebSocketRoute } from '@playwright/test';
import { addTask, createProjectAndOpen, newAccount, PASSWORD, register } from './helpers';

const api = 'http://localhost:5000/api';

async function accessToken(page: Page): Promise<string> {
  return page.evaluate(() => JSON.parse(localStorage.getItem('saas.session.v2')!).token);
}

test.describe('projects', () => {
  test('a new workspace shows the empty state, then a created project, and search narrows the list', async ({ page }) => {
    await register(page);
    await page.goto('/projects');
    await expect(page.getByText('No projects yet')).toBeVisible();

    await page.getByRole('button', { name: 'New project' }).first().click();
    await page.locator('#pname').fill('Website redesign');
    await page.getByRole('button', { name: 'Create project' }).click();
    await expect(page.getByRole('heading', { name: 'Website redesign' })).toBeVisible();

    await page.locator('input[type=search]').fill('zzzz');
    await expect(page.getByText('No projects match your search')).toBeVisible();
    await page.locator('input[type=search]').fill('');
    await expect(page.getByRole('heading', { name: 'Website redesign' })).toBeVisible();
  });

  test("another company's projects are never visible", async ({ page, browser }) => {
    await register(page);
    await createProjectAndOpen(page, 'Private to the first company');

    const other = await (await browser.newContext()).newPage();
    await register(other);
    await other.goto('/projects');
    await expect(other.getByText('No projects yet')).toBeVisible();
    await expect(other.getByText('Private to the first company')).toHaveCount(0);
    const projectId = new URL(page.url()).pathname.split('/').at(-1)!;
    const token = await accessToken(other);
    const connection = new HubConnectionBuilder().withUrl(`${api}/hubs/project-board`, {
      accessTokenFactory: () => token,
      transport: HttpTransportType.LongPolling,
      withCredentials: false,
    }).build();
    await connection.start();
    try {
      expect(await connection.invoke('WatchProject', projectId)).toBe(false);
    } finally {
      await connection.stop();
    }
    await other.context().close();
  });
});

test.describe('board', () => {
  test('teammates see moves and edits live and can recover a conflicting draft', async ({ page, browser, baseURL }) => {
    await page.emulateMedia({ reducedMotion: 'no-preference' });
    await register(page);
    await createProjectAndOpen(page);
    await addTask(page, 'Initial title');
    await expect(page.getByText('Live updates', { exact: true })).toBeVisible();

    const teammate = newAccount('Teammate');
    const invite = await page.request.post(`${api}/invitations`, {
      headers: { Authorization: `Bearer ${await accessToken(page)}` },
      data: { email: teammate.email, role: 'Member' },
    });
    expect(invite.ok()).toBe(true);
    const { token } = await invite.json();
    const context = await browser.newContext({ baseURL, reducedMotion: 'reduce' });
    try {
      const peer = await context.newPage();
      let socket: WebSocketRoute | undefined;
      await peer.routeWebSocket(/\/api\/hubs\/project-board/, (route) => {
        socket = route;
        route.connectToServer();
      });
      await peer.goto(`/auth/accept-invite?token=${encodeURIComponent(token)}`);
      await peer.locator('#name').fill(teammate.fullName);
      await peer.locator('#password').fill(PASSWORD);
      await peer.locator('button[type=submit]').click();
      await expect(peer).toHaveURL(/\/dashboard/);
      await peer.goto(page.url());
      await expect(peer.getByText('Live updates', { exact: true })).toBeVisible();

      const inProgress = (tab: Page) => tab.getByRole('region', { name: 'In progress column' });
      const open = (tab: Page, title: string) => tab.locator('[draggable=true]').filter({ hasText: title }).getByRole('button').first().click();
      const save = (tab: Page) => tab.getByRole('button', { name: 'Save changes' }).click();
      await open(page, 'Initial title');
      await page.locator('#d-title').fill('Renamed while moving');
      await peer.locator('[draggable=true]').first().dragTo(inProgress(peer));
      await expect(inProgress(page).getByText('Initial title', { exact: true })).toBeVisible();
      const animation = (tab: Page) => inProgress(tab).locator('[draggable=true]').evaluate((card) => getComputedStyle(card).animationName);
      expect(await animation(page)).toBe('board-card-enter');
      expect(await animation(peer)).toBe('none');
      await save(page);
      await expect(inProgress(peer).getByText('Renamed while moving', { exact: true })).toBeVisible();
      await expect(page.getByRole('dialog')).toHaveCount(0);

      await open(peer, 'Renamed while moving');
      await peer.locator('#d-title').fill('Teammate draft');
      await open(page, 'Renamed while moving');
      await page.locator('#d-desc').fill('Added by the first teammate');
      await save(page);
      await expect(page.getByRole('dialog')).toHaveCount(0);
      await save(peer);
      await expect(peer.getByText('This task changed. Your draft is still here.')).toBeVisible();
      await expect(peer.locator('#d-title')).toHaveValue('Teammate draft');
      await peer.getByRole('button', { name: 'Apply my edits to latest version' }).click();
      await expect(peer.locator('#d-desc')).toHaveValue('Added by the first teammate');
      await save(peer);
      await expect(inProgress(page).getByText('Teammate draft', { exact: true })).toBeVisible();

      const previousSocket = socket;
      expect(previousSocket).toBeDefined();
      await previousSocket!.close({ code: 1001, reason: 'Test reconnect' });
      await expect.poll(() => socket !== previousSocket).toBe(true);
      await expect(peer.getByText('Live updates', { exact: true })).toBeVisible();
      await addTask(page, 'Added after reconnect');
      await expect(peer.getByText('Added after reconnect', { exact: true })).toBeVisible();
    } finally {
      await context.close();
    }
  });

  test('a task added with Enter appears in a column and clears the field', async ({ page }) => {
    await register(page);
    await createProjectAndOpen(page);
    await addTask(page, 'Draft the homepage');
    await expect(page.getByLabel('New task title')).toHaveValue('');
  });

  test('dragging a task to another column moves it, and the move survives a reload', async ({ page }) => {
    await register(page);
    await createProjectAndOpen(page);
    await addTask(page, 'Move me');

    const columns = page.locator("[aria-label$=' column']");
    // The board moves the card at once and rolls it back if the server refuses, so what is on screen
    // straight after the drop is only a promise. Wait for the server's answer before checking the result
    // or reloading; a reload sooner would abort the request and lose the move.
    const stored = page.waitForResponse((r) => /\/tasks\/[^/]+\/status$/.test(r.url()) && r.request().method() === 'PATCH');
    await columns.nth(0).locator('[draggable=true]').first().dragTo(columns.nth(1));
    expect((await stored).ok()).toBe(true);
    await expect(columns.nth(1).locator('[draggable=true]')).toHaveCount(1);
    await expect(columns.nth(0).locator('[draggable=true]')).toHaveCount(0);

    await page.reload();
    await expect(columns.nth(1).locator('[draggable=true]')).toHaveCount(1);
  });

  test('the task drawer takes a comment, Save stores the edit and closes it, and both are there on reopening', async ({ page }) => {
    await register(page);
    await createProjectAndOpen(page);
    await addTask(page, 'Write the brief');

    const open = () => page.locator('[draggable=true]').first().locator('button').first().click();
    await open();
    await page.locator('#d-desc').fill('Hero, features, footer.');
    await page.getByLabel('Write a comment').fill('Looks good');
    await page.getByRole('button', { name: 'Post' }).click();
    await expect(page.getByRole('dialog').getByText('Looks good')).toBeVisible();

    // Save closes the drawer by design.
    await page.getByRole('button', { name: /^Save/ }).click();
    await expect(page.getByRole('dialog')).toHaveCount(0);

    await open();
    await expect(page.locator('#d-desc')).toHaveValue('Hero, features, footer.');
    await expect(page.getByRole('dialog').getByText('Looks good')).toBeVisible();
    await page.getByRole('button', { name: 'Close', exact: true }).click();
    await expect(page.getByRole('dialog')).toHaveCount(0);
  });

  test('filtering by text hides tasks that do not match', async ({ page }) => {
    await register(page);
    await createProjectAndOpen(page);
    await addTask(page, 'Homepage copy');
    await addTask(page, 'Pricing table');

    await page.getByLabel('Filter tasks').fill('homepage');
    await expect(page.locator('[draggable=true]')).toHaveCount(1);
    await page.getByLabel('Filter tasks').fill('nothing-matches-this');
    await expect(page.locator('[draggable=true]')).toHaveCount(0);
  });
});

// Regression: a task created with priority Low used to be stored as Medium (Low is the enum's zero value
// and the column also had a database default). The API tests cover it directly; this checks it end to end.
//
// The title must not contain the word "Low": the card shows the title and the priority badge side by
// side, and an earlier version of this test passed against the bug by matching its own title.
test.describe('regression: task priority', () => {
  test('each priority chosen when adding a task is the one shown after a reload', async ({ page }) => {
    await register(page);
    await createProjectAndOpen(page);
    for (const [title, priority] of [['Alpha job', 'Low'], ['Bravo job', 'Medium'], ['Charlie job', 'High']] as const) {
      await page.getByLabel('Priority', { exact: true }).selectOption(priority);
      await addTask(page, title);
    }

    await page.reload();
    for (const [title, priority] of [['Alpha job', 'Low'], ['Bravo job', 'Medium'], ['Charlie job', 'High']] as const) {
      const card = page.locator('[draggable=true]').filter({ hasText: title });
      // The badge is the only element on the card with the priority as its whole text.
      await expect(card.getByText(priority, { exact: true })).toBeVisible();
    }
    await expect(page.locator('[draggable=true]').filter({ hasText: 'Alpha job' }).getByText('Medium', { exact: true })).toHaveCount(0);
  });
});
