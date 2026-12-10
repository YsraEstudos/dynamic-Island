// Testes da lógica pura do userscript: node guard.test.cjs
const assert = require('node:assert');
const guard = require('./dynamic-island-guard.user.js');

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

check('detectBrowser identifica Edge, Chrome, Firefox e Opera pelo user-agent', () => {
    assert.strictEqual(guard.detectBrowser('Mozilla/5.0 ... Chrome/131.0 Safari/537.36 Edg/131.0'), 'edge');
    assert.strictEqual(guard.detectBrowser('Mozilla/5.0 ... Chrome/131.0 Safari/537.36'), 'chrome');
    assert.strictEqual(guard.detectBrowser('Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:133.0) Gecko/20100101 Firefox/133.0'), 'firefox');
    assert.strictEqual(guard.detectBrowser('Mozilla/5.0 ... Chrome/131.0 Safari/537.36 OPR/106.0'), 'opera');
    assert.strictEqual(guard.detectBrowser('curl/8.0'), 'browser');
});

check('heartbeat aponta para o Dynamic Island local e carrega a fonte', () => {
    assert.ok(guard.HEARTBEAT_URL.startsWith('http://127.0.0.1:31737/heartbeat'));
    assert.ok(guard.heartbeatUrlFor('edge-ab12cd34').endsWith('&src=edge-ab12cd34'));
    assert.strictEqual(guard.heartbeatUrlFor(''), guard.HEARTBEAT_URL);
});

console.log(`\n${passed} testes passaram.`);
