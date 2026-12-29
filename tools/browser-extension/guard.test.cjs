// Testes da lógica pura da extensão: node guard.test.cjs
const assert = require('node:assert');
const guard = require('./extension/guard.js');

let passed = 0;
function check(name, fn) {
    fn();
    passed++;
    console.log('ok -', name);
}

check('normalizeHandle remove @ e baixa a caixa', () => {
    assert.strictEqual(guard.normalizeHandle('@_ISRAELITA'), '_israelita');
    assert.strictEqual(guard.normalizeHandle('  @user '), 'user');
});

check('handleFromHref pega o primeiro segmento', () => {
    assert.strictEqual(guard.handleFromHref('/_israelita'), '_israelita');
    assert.strictEqual(guard.handleFromHref('https://x.com/otheruser/status/123'), 'otheruser');
    assert.strictEqual(guard.handleFromHref('/'), '');
});

check('handleFromAvatarTestId e handleFromText', () => {
    assert.strictEqual(guard.handleFromAvatarTestId('UserAvatar-Container-IEstudos45852'), 'iestudos45852');
    assert.strictEqual(guard.handleFromAvatarTestId('something-else'), '');
    assert.strictEqual(guard.handleFromText('Israel Xavier / ESTUDOS\n@IEstudos45852'), 'iestudos45852');
    assert.strictEqual(guard.handleFromText('Mudar para @_israelita'), '_israelita');
    assert.strictEqual(guard.handleFromText('sem handle aqui'), '');
});

check('firstOtherHandle escolhe a primeira conta diferente da bloqueada', () => {
    assert.strictEqual(guard.firstOtherHandle(['_israelita', 'IEstudos45852'], '_israelita'), 'iestudos45852');
    assert.strictEqual(guard.firstOtherHandle(['_ISRAELITA', 'OutrA'], '_israelita'), 'outra');
    assert.strictEqual(guard.firstOtherHandle(['_israelita'], '_israelita'), '');
    assert.strictEqual(guard.firstOtherHandle([], '_israelita'), '');
});

function fakeDoc({ switcherHref, switcherText, switcherAvatar, profileHref } = {}) {
    const switcher = (switcherHref === undefined && switcherText === undefined && switcherAvatar === undefined)
        ? null
        : {
            innerText: switcherText || '',
            textContent: switcherText || '',
            getAttribute: () => null,
            querySelector(sel) {
                if (sel.includes('UserAvatar-Container-')) {
                    return switcherAvatar ? { getAttribute: () => switcherAvatar } : null;
                }
                if (sel.includes('a[href]')) {
                    return switcherHref ? { getAttribute: () => switcherHref } : null;
                }
                return null;
            }
        };
    return {
        querySelector(sel) {
            if (sel.includes('SideNav_AccountSwitcher_Button')) return switcher;
            if (sel.includes('AppTabBar_Profile_Link')) {
                return profileHref ? { getAttribute: () => profileHref } : null;
            }
            return null;
        },
        querySelectorAll() { return []; }
    };
}

check('conta logada vem da barra lateral, não da página visitada', () => {
    assert.strictEqual(guard.extractLoggedHandle(fakeDoc({ switcherAvatar: 'UserAvatar-Container-_israelita' })), '_israelita');
    assert.strictEqual(guard.extractLoggedHandle(fakeDoc({ switcherHref: '/_israelita' })), '_israelita');
    assert.strictEqual(guard.extractLoggedHandle(fakeDoc({ switcherHref: '/outraconta' })), 'outraconta');
    assert.strictEqual(guard.extractLoggedHandle(fakeDoc({ switcherText: 'ysrael\n@_israelita' })), '_israelita');
    assert.strictEqual(guard.extractLoggedHandle(fakeDoc({ profileHref: '/_israelita' })), '_israelita');
    assert.strictEqual(guard.extractLoggedHandle(fakeDoc({})), '');
});

check('isBlockedAccount só casa a conta bloqueada', () => {
    assert.strictEqual(guard.BLOCKED_HANDLE, '_israelita');
    assert.strictEqual(guard.isBlockedAccount(fakeDoc({ switcherText: 'ysrael\n@_israelita' })), true);
    assert.strictEqual(guard.isBlockedAccount(fakeDoc({ switcherText: 'Israel Xavier / ESTUDOS\n@IEstudos45852' })), false);
    assert.strictEqual(guard.isBlockedAccount(fakeDoc({})), false);
});

function fakeCell({ avatar, aria, text }) {
    return {
        getAttribute: (name) => (name === 'aria-label' ? (aria || null) : null),
        innerText: text || '',
        textContent: text || '',
        querySelector(sel) {
            if (sel.includes('UserAvatar-Container-')) {
                return avatar ? { getAttribute: () => avatar } : null;
            }
            return null;
        }
    };
}

check('findSwitchTarget acha a outra conta no menu e ignora logout', () => {
    const blockedCell = fakeCell({ avatar: 'UserAvatar-Container-_israelita', text: 'ysrael\n@_israelita' });
    const otherCell = fakeCell({ aria: 'Mudar para @IEstudos45852', avatar: 'UserAvatar-Container-IEstudos45852', text: 'Israel Xavier / ESTUDOS\n@IEstudos45852\n2' });
    const logoutCell = fakeCell({ text: 'Sair de @_israelita' });
    const doc = {
        querySelector(sel) { return sel.includes('[role="menu"]') ? { querySelectorAll: () => [blockedCell, otherCell, logoutCell] } : null; },
        querySelectorAll() { return []; }
    };
    assert.strictEqual(guard.findSwitchTarget(doc, '_israelita'), otherCell);

    const onlyBlocked = {
        querySelector(sel) { return sel.includes('[role="menu"]') ? { querySelectorAll: () => [blockedCell, logoutCell] } : null; },
        querySelectorAll() { return []; }
    };
    assert.strictEqual(guard.findSwitchTarget(onlyBlocked, '_israelita'), null);
});

check('handleOfAccountCandidate lê avatar, aria e texto', () => {
    assert.strictEqual(guard.handleOfAccountCandidate(fakeCell({ avatar: 'UserAvatar-Container-IEstudos45852', text: 'x' })), 'iestudos45852');
    assert.strictEqual(guard.handleOfAccountCandidate(fakeCell({ aria: 'Switch to @SomeUser', text: 'x' })), 'someuser');
    assert.strictEqual(guard.handleOfAccountCandidate(fakeCell({ text: 'Nome\n@outro' })), 'outro');
});

check('isXHost aceita as variantes e rejeita falsos', () => {
    assert.strictEqual(guard.isXHost('x.com'), true);
    assert.strictEqual(guard.isXHost('mobile.twitter.com'), true);
    assert.strictEqual(guard.isXHost('notx.com'), false);
    assert.strictEqual(guard.isXHost('nitter.net'), false);
});

check('isAdultHost por domínio e por rótulo exato', () => {
    assert.strictEqual(guard.isAdultHost('www.xvideos.com'), true);
    assert.strictEqual(guard.isAdultHost('cdn.pornhub.com'), true);
    assert.strictEqual(guard.isAdultHost('sex.com'), true);
    assert.strictEqual(guard.isAdultHost('essex.gov.uk'), false);
    assert.strictEqual(guard.isAdultHost('sussex.ac.uk'), false);
    assert.strictEqual(guard.isAdultHost('example.com'), false);
});

check('hasAdultWords pega pornô e não pega uso comum', () => {
    assert.strictEqual(guard.hasAdultWords('Watch porn videos free'), true);
    assert.strictEqual(guard.hasAdultWords('xxx videos'), true);
    assert.strictEqual(guard.hasAdultWords('Sex education for teens'), false);
    assert.strictEqual(guard.hasAdultWords('Sussex county council'), false);
    assert.strictEqual(guard.hasAdultWords('Home / X'), false);
});

check('isAdultUrl cobre host e caminho/busca', () => {
    assert.strictEqual(guard.isAdultUrl('https://x.com/home'), false);
    assert.strictEqual(guard.isAdultUrl('https://www.xvideos.com/video123'), true);
    assert.strictEqual(guard.isAdultUrl('https://example.com/watch?search=porn'), true);
});

const fs = require('node:fs');
const path = require('node:path');
const { buildRules, TOKEN_REGEX } = require('./build-rules.cjs');

check('rules.json está em dia com a lista do guard.js (rode node build-rules.cjs)', () => {
    const onDisk = JSON.parse(fs.readFileSync(path.join(__dirname, 'extension', 'rules.json'), 'utf8'));
    assert.deepStrictEqual(onDisk, buildRules());
});

check('regra de rede por token concorda com isAdultHost', () => {
    const re = new RegExp(TOKEN_REGEX, 'i');
    const hosts = ['sex.com', 'www.porn.net', 'my-xxx-site.org', 'hentai.tv', 'adult.example.com',
        'essex.ac.uk', 'sussex.com', 'x.com', 'twitter.com', 'example.com', 'pornhubx.com', 'sexy.com'];
    for (const host of hosts) {
        // A regra de rede só cobre tokens; domínios da lista fixa vão pela regra requestDomains.
        const expected = guard.tokensOf(host.replace(/\.$/, '')).some(t => require('./build-rules.cjs').TOKENS.includes(t));
        assert.strictEqual(re.test('https://' + host + '/'), expected, host);
        assert.strictEqual(re.test('https://' + host + ':8080/a?b'), expected, host + ' com porta');
    }
});

check('manifest MV3 carrega guard.js e rules.json', () => {
    const m = JSON.parse(fs.readFileSync(path.join(__dirname, 'extension', 'manifest.json'), 'utf8'));
    assert.strictEqual(m.manifest_version, 3);
    assert.deepStrictEqual(m.content_scripts[0].js, ['guard.js']);
    assert.strictEqual(m.content_scripts[0].run_at, 'document_start');
    assert.strictEqual(m.declarative_net_request.rule_resources[0].path, 'rules.json');
    for (const icon of Object.values(m.icons)) assert.ok(fs.existsSync(path.join(__dirname, 'extension', icon)), icon);
});

check('blockedMessage retorna mensagens corretas para ban e sessão inativa', () => {
    assert.ok(guard.blockedMessage('banned').includes('24h'));
    assert.ok(guard.blockedMessage('session-inactive').includes('Rotina Blindada'));
    assert.ok(guard.blockedMessage('no-balance').includes('Sem saldo'));
    assert.ok(guard.blockedMessage('account').includes('conta'));
    assert.ok(guard.blockedMessage('adult').includes('adulto'));
});

console.log(`\n${passed} testes passaram.`);
