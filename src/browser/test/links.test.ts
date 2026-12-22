import * as assert from 'node:assert/strict';
import { test } from 'node:test';
import { linkTarget } from '../links';

test('web links follow the setting, defaulting to beside', () => {
  assert.equal(linkTarget('https://example.org/page', undefined), 'beside');
  assert.equal(linkTarget('http://example.com', 'active'), 'active');
  assert.equal(linkTarget('HTTPS://EXAMPLE.COM', 'external'), 'external');
  assert.equal(linkTarget('https://example.com', 'nonsense'), 'beside');
});

test('links that could start a program are not opened', () => {
  for (const url of ['file:///Applications/Calculator.app', 'FILE:///etc/passwd', 'vscode://publisher.ext/run', 'command:workbench.action.quit', 'ms-msdt:/id', 'javascript:alert(1)', 'data:text/html,x', '//host/share', '']) {
    assert.equal(linkTarget(url, 'beside'), 'blocked', url);
    assert.equal(linkTarget(url, 'external'), 'blocked', url);
  }
});

test('mail, phone, Zotero and Obsidian links go to the system', () => {
  assert.equal(linkTarget('mailto:someone@example.com', 'beside'), 'external');
  assert.equal(linkTarget('zotero://select/items/ABC', 'active'), 'external');
  assert.equal(linkTarget('obsidian://open?vault=x', undefined), 'external');
});
