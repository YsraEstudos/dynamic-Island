// Dynamic Island Guard — content script da extensão (Edge/Chrome).
// Mesma lógica do antigo userscript do Tampermonkey, sem heartbeat: quem cobra a extensão é o
// vigia do Dynamic Island.
(function () {
    'use strict';

    // ---- Configuração ----
    var BLOCKED_HANDLE = '_israelita'; // conta logada que nunca pode ficar no X (sem o @)

    var X_HOSTS = ['x.com', 'twitter.com'];

    // Domínios adultos conhecidos (mesma família da lista do Dynamic Island).
    var ADULT_HOSTS = [
        'pornhub.com', 'pornhubpremium.com', 'xvideos.com', 'xnxx.com', 'xhamster.com',
        'redtube.com', 'youporn.com', 'tube8.com', 'spankbang.com', 'eporner.com',
        'chaturbate.com', 'stripchat.com', 'bongacams.com', 'camsoda.com', 'livejasmine.com',
        'brazzers.com', 'realitykings.com', 'naughtyamerica.com', 'motherless.com', 'tnaflix.com',
        'thumbzilla.com', 'beeg.com', 'onlyfans.com', 'fansly.com', 'manyvids.com',
        'fapello.com', 'erome.com', 'redgifs.com', 'tubegalore.com', 'sunporno.com',
        'hqporner.com', 'xvideos2.com', 'porntrex.com', 'hentaivideos.net', 'hanime.tv',
        'rule34.xxx', 'e-hentai.org', 'nhentai.net', 'xvideosx.com', 'xnxx.es'
    ];

    // Tokens exatos de um rótulo do host (ex.: "sex" em sex.com). "essex"/"sussex" não casam: o rótulo inteiro é comparado.
    var ADULT_HOST_TOKENS = ['porn', 'porno', 'xxx', 'sex', 'sexo', 'hentai', 'nsfw', 'nudes', 'nude', 'adult', 'erotic', 'putaria', 'onlyfans'];

    // ---- Funções puras (testáveis fora do navegador) ----

    function normalizeHandle(value) {
        return String(value || '').trim().replace(/^@+/, '').toLowerCase();
    }

    function tokensOf(text) {
        return String(text || '').toLowerCase().split(/[^a-z0-9à-ÿ]+/).filter(Boolean);
    }

    function isXHost(hostname) {
        var host = String(hostname || '').toLowerCase().replace(/\.$/, '');
        return X_HOSTS.some(function (d) { return host === d || host.endsWith('.' + d); });
    }

    function isAdultHost(hostname) {
        var host = String(hostname || '').toLowerCase().replace(/\.$/, '');
        if (!host) return false;
        if (ADULT_HOSTS.some(function (d) { return host === d || host.endsWith('.' + d); })) return true;
        return tokensOf(host).some(function (t) { return ADULT_HOST_TOKENS.indexOf(t) >= 0; });
    }

    function hasAdultWords(text) {
        var t = String(text || '').toLowerCase();
        if (!t) return false;
        if (/\bporn|hentai|nsfw|onlyfans|putaria| safad[ao]/.test(t)) return true;
        if (/\bxxx\b/.test(t)) return true;
        if (/\bnudes?\b/.test(t)) return true;
        if (/\bsex\s*(videos?|cams?|cam|shop)\b/.test(t)) return true;
        if (/\b(vídeos?|videos?)\s+(de\s+)?sexo\b/.test(t)) return true;
        if (/\bsexo\s*(explícito|grátis|gratis|amador)\b/.test(t)) return true;
        return false;
    }

    function isAdultUrl(urlString) {
        try {
            var u = new URL(urlString);
            if (isAdultHost(u.hostname)) return true;
            return hasAdultWords(decodeURIComponent(u.pathname + ' ' + u.search).replace(/\+/g, ' '));
        } catch (e) {
            return hasAdultWords(String(urlString || ''));
        }
    }

    // Primeiro segmento de um href do X: "/_jsraelita" -> "_jsraelita".
    function handleFromHref(href) {
        try {
            var pathname = new URL(String(href), 'https://x.com').pathname;
            var parts = pathname.split('/').filter(Boolean);
            return parts.length ? normalizeHandle(parts[0]) : '';
        } catch (e) {
            return '';
        }
    }

    // "UserAvatar-Container-IEstudos45852" -> "iestudos45852" (presente só em algumas cargas do X).
    function handleFromAvatarTestId(testId) {
        var prefix = 'UserAvatar-Container-';
        var value = String(testId || '');
        return value.indexOf(prefix) === 0 ? normalizeHandle(value.slice(prefix.length)) : '';
    }

    // Primeiro @handle num texto de botão/menu (nome na linha, @handle na seguinte).
    function handleFromText(text) {
        var value = String(text || '');
        var m = /(?:^|\n)@([A-Za-z0-9_]+)/.exec(value) || /@([A-Za-z0-9_]+)/.exec(value);
        return m ? normalizeHandle(m[1]) : '';
    }

    // Primeira conta diferente da bloqueada numa lista de handles; '' quando não há outra.
    function firstOtherHandle(handles, blockedHandle) {
        var blocked = normalizeHandle(blockedHandle);
        var list = handles || [];
        for (var i = 0; i < list.length; i++) {
            var handle = normalizeHandle(list[i]);
            if (handle && handle !== blocked) return handle;
        }
        return '';
    }

    // Botão da própria conta na barra lateral. O X tem duas variantes de página: uma com
    // data-testid (SideNav_AccountSwitcher_Button) e outra, após recarregar/trocar de conta,
    // quase sem testid nenhum — nessa, só o aria-label "Menu da conta"/"Account menu" + @ no texto.
    function findAccountButton(doc) {
        var scope = doc || document;
        var byTestId = scope.querySelector('button[data-testid="SideNav_AccountSwitcher_Button"], [data-testid="SideNav_AccountSwitcher_Button"]');
        if (byTestId) return byTestId;
        var buttons = scope.querySelectorAll('button[aria-label]');
        for (var i = 0; i < buttons.length; i++) {
            var label = buttons[i].getAttribute('aria-label') || '';
            if (/^(Menu da conta|Account menu)$/i.test(label) && /@/.test(buttons[i].innerText || '')) return buttons[i];
        }
        return null;
    }

    // Conta LOGADA, lida da barra lateral do X (o botão da própria conta) — não da página visitada.
    // Visitar o perfil da conta bloqueada logado em outra conta NÃO retorna a conta bloqueada aqui.
    function extractLoggedHandle(doc) {
        var scope = doc || document;

        var switcher = findAccountButton(scope);
        if (switcher) {
            var avatar = switcher.querySelector('[data-testid^="UserAvatar-Container-"]');
            var fromAvatar = avatar ? handleFromAvatarTestId(avatar.getAttribute('data-testid')) : '';
            if (fromAvatar) return fromAvatar;
            var link = switcher.querySelector('a[href]');
            var fromLink = link ? handleFromHref(link.getAttribute('href')) : '';
            if (fromLink) return fromLink;
            var fromText = handleFromText(switcher.innerText || switcher.textContent || '');
            if (fromText) return fromText;
        }

        var profileLink = scope.querySelector('a[data-testid="AppTabBar_Profile_Link"]')
            || scope.querySelector('a[aria-label="Perfil"], a[aria-label="Profile"]');
        if (profileLink) {
            var own = handleFromHref(profileLink.getAttribute('href'));
            if (own) return own;
        }

        return '';
    }

    // Handle de um item clicável do menu de contas: avatar, aria-label ("Mudar para @x") ou texto.
    function handleOfAccountCandidate(el) {
        if (!el) return '';
        var avatar = el.querySelector ? el.querySelector('[data-testid^="UserAvatar-Container-"]') : null;
        var fromAvatar = avatar ? handleFromAvatarTestId(avatar.getAttribute('data-testid')) : '';
        if (fromAvatar) return fromAvatar;
        var fromAria = handleFromText(el.getAttribute('aria-label') || '');
        if (fromAria) return fromAria;
        return handleFromText(el.innerText || el.textContent || '');
    }

    // Alvo da troca: primeiro item clicável do menu de contas (ou botão "Mudar para @outra")
    // cuja conta não é a bloqueada. Itens de logout são ignorados.
    function findSwitchTarget(doc, blockedHandle) {
        var scope = doc || document;
        var blocked = normalizeHandle(blockedHandle);
        var candidates = [];

        var menu = scope.querySelector('[role="menu"]');
        if (menu) {
            Array.prototype.push.apply(candidates, menu.querySelectorAll('[role="menuitemradio"], [role="menuitem"], button'));
        }
        Array.prototype.push.apply(candidates, scope.querySelectorAll('button[data-testid="UserCell"]'));

        for (var i = 0; i < candidates.length; i++) {
            var el = candidates[i];
            var text = el.innerText || el.textContent || '';
            if (/Sair de|Log out/i.test(text)) continue;
            var handle = handleOfAccountCandidate(el);
            if (handle && handle !== blocked) return el;
        }
        return null;
    }

    function isBlockedAccount(doc) {
        return extractLoggedHandle(doc) === normalizeHandle(BLOCKED_HANDLE);
    }

    function blockedMessage(reason) {
        if (reason === 'account') return 'Esta conta está bloqueada no X.';
        if (reason === 'banned') return 'Twitter/X bloqueado por 24h (mentir registrado no Rotina Blindada).';
        if (reason === 'session-inactive') return 'Clique em Usar na Rotina Blindada para abrir o Twitter.';
        if (reason === 'no-balance') return 'Sem saldo de Twitter disponível no Rotina Blindada.';
        return 'Conteúdo adulto bloqueado.';
    }

    // Exporta as funções puras para os testes (guard.test.cjs) e para build-rules.cjs; no navegador, module não existe.
    if (typeof module !== 'undefined' && module.exports) {
        module.exports = {
            normalizeHandle: normalizeHandle,
            tokensOf: tokensOf,
            isXHost: isXHost,
            isAdultHost: isAdultHost,
            hasAdultWords: hasAdultWords,
            isAdultUrl: isAdultUrl,
            handleFromHref: handleFromHref,
            handleFromAvatarTestId: handleFromAvatarTestId,
            handleFromText: handleFromText,
            firstOtherHandle: firstOtherHandle,
            findAccountButton: findAccountButton,
            extractLoggedHandle: extractLoggedHandle,
            handleOfAccountCandidate: handleOfAccountCandidate,
            findSwitchTarget: findSwitchTarget,
            isBlockedAccount: isBlockedAccount,
            blockedMessage: blockedMessage,
            BLOCKED_HANDLE: BLOCKED_HANDLE,
            ADULT_HOSTS: ADULT_HOSTS
        };
    }

    // ---- Execução no navegador ----
    if (typeof document === 'undefined' || typeof window === 'undefined') return;

    var closed = false;
    var xTimer = null;
    var titleObserver = null;
    var switching = false;
    var switchPollTimer = null;
    var switchWatchTimer = null;
    var SWITCH_STORAGE_KEY = 'di-guard-switch-attempt';

    function blockedScreen(reason) {
        var msg = blockedMessage(reason);
        return '<!doctype html><html lang="pt-BR"><head><meta charset="utf-8"><title>Bloqueado</title></head>' +
            '<body style="margin:0;background:#000;color:#fff;font-family:system-ui,sans-serif;display:flex;min-height:100vh;align-items:center;justify-content:center;text-align:center">' +
            '<div><h1 style="font-size:28px;margin:0 0 8px">Bloqueado</h1><p style="opacity:.75;margin:0">' + msg + '</p></div></body></html>';
    }

    function replaceWithBlockedScreen(reason) {
        try {
            document.open();
            document.write(blockedScreen(reason));
            document.close();
        } catch (e) {
            try { document.documentElement.innerHTML = blockedScreen(reason); } catch (e2) { }
        }
    }

    // Fecha na hora. navigateBlank (detecção antes da página carregar) troca o endereço por about:blank,
    // sem deixar nada piscar na tela; nas detecções tardias tenta window.close() e cobre a página com a tela de bloqueio.
    function closeNow(reason, navigateBlank) {
        if (closed) return;
        closed = true;
        if (xTimer !== null) { clearInterval(xTimer); xTimer = null; }
        if (switchPollTimer !== null) { clearInterval(switchPollTimer); switchPollTimer = null; }
        if (switchWatchTimer !== null) { clearInterval(switchWatchTimer); switchWatchTimer = null; }
        try { window.close(); } catch (e) { }
        if (navigateBlank) {
            try { window.location.replace('about:blank'); } catch (e) { }
            return;
        }
        setTimeout(function () { replaceWithBlockedScreen(reason); }, 150);
    }

    function checkTitle() {
        if (closed) return;
        if (hasAdultWords(document.title || '')) closeNow('adult', false);
    }

    function checkUrl() {
        if (closed) return;
        if (isAdultUrl(window.location.href)) closeNow('adult', true);
    }

    function watchTitle() {
        if (titleObserver) return;
        var titleEl = document.querySelector('title');
        if (!titleEl) return;
        titleObserver = new MutationObserver(function () { checkTitle(); });
        titleObserver.observe(titleEl, { childList: true, characterData: true, subtree: true });
        checkTitle();
    }

    function recentSwitchAttempt() {
        try {
            var ts = parseInt(window.sessionStorage.getItem(SWITCH_STORAGE_KEY) || '', 10);
            return !!ts && (Date.now() - ts) < 20000;
        } catch (e) {
            return false;
        }
    }

    function clearSwitchAttempt() {
        try { window.sessionStorage.removeItem(SWITCH_STORAGE_KEY); } catch (e) { }
    }

    // Depois do clique na outra conta, espera a troca se completar (o X recarrega a página).
    // Se continuar na conta bloqueada após o prazo, aí sim bloqueia a tela.
    function beginWatchOutcome() {
        if (switchWatchTimer !== null) return;
        var deadline = Date.now() + 8000;
        switchWatchTimer = setInterval(function () {
            if (closed) return;
            var handle = extractLoggedHandle(document);
            if (handle && handle !== normalizeHandle(BLOCKED_HANDLE)) {
                clearInterval(switchWatchTimer); switchWatchTimer = null;
                switching = false;
                clearSwitchAttempt();
                return;
            }
            if (Date.now() > deadline) {
                clearInterval(switchWatchTimer); switchWatchTimer = null;
                switching = false;
                closeNow('account', false);
            }
        }, 400);
    }

    function clickSwitchTarget(target) {
        try { window.sessionStorage.setItem(SWITCH_STORAGE_KEY, String(Date.now())); } catch (e) { }
        try {
            target.click();
        } catch (e) {
            switching = false;
            closeNow('account', false);
            return;
        }
        beginWatchOutcome();
    }

    // Troca para a outra conta adicionada em vez de fechar: abre o menu da conta, espera o
    // item da outra conta aparecer (até ~3s) e clica nele. Sem outra conta, bloqueia a página.
    function trySwitchAccount() {
        if (closed || switching) return;

        // Acabamos de trocar (inclusive se a página recarregou): só observa o resultado.
        if (recentSwitchAttempt()) {
            switching = true;
            beginWatchOutcome();
            return;
        }

        var target = findSwitchTarget(document, BLOCKED_HANDLE);
        if (target) {
            switching = true;
            clickSwitchTarget(target);
            return;
        }

        var switcher = findAccountButton(document);
        if (!switcher) {
            closeNow('account', false);
            return;
        }

        switching = true;
        switcher.click();
        var tries = 0;
        switchPollTimer = setInterval(function () {
            if (closed) return;
            var found = findSwitchTarget(document, BLOCKED_HANDLE);
            if (found) {
                clearInterval(switchPollTimer); switchPollTimer = null;
                clickSwitchTarget(found);
                return;
            }
            if (++tries >= 20) { // ~3s procurando a outra conta no menu
                clearInterval(switchPollTimer); switchPollTimer = null;
                switching = false;
                closeNow('account', false);
            }
        }, 150);
    }

    function checkXBalance() {
        if (closed) return;
        if (typeof chrome === 'undefined' || !chrome.runtime || !chrome.runtime.sendMessage) return;
        try {
            chrome.runtime.sendMessage({ type: 'check-x-access' }, function (res) {
                if (chrome.runtime.lastError || !res) return;
                if (res.allowed === false) closeNow(res.reason || 'no-balance', false);
            });
        } catch (e) { }
    }

    function syncRotinaBridge() {
        var bridgeEl = document.getElementById('rotina-twitter-dml');
        if (!bridgeEl) return;
        if (typeof chrome === 'undefined' || !chrome.runtime || !chrome.runtime.sendMessage) return;
        var rawSec = parseInt(bridgeEl.getAttribute('data-twitter-seconds') || '0', 10);
        var secondsRemaining = isNaN(rawSec) ? 0 : Math.max(0, rawSec);
        try {
            chrome.runtime.sendMessage({ type: 'rotina-dom-state', secondsRemaining: secondsRemaining }, function (res) {
                if (chrome.runtime.lastError || !res) return;
                if (res.consumeDelta && res.consumeDelta > 0) {
                    window.dispatchEvent(new CustomEvent('rotina-twitter-consume', {
                        detail: { seconds: res.consumeDelta }
                    }));
                }
            });
        } catch (e) { }
    }

    function checkX() {
        if (closed) return;
        if (isAdultUrl(window.location.href)) { closeNow('adult', true); return; }
        checkTitle();
        if (closed || !isXHost(window.location.hostname)) return;

        checkXBalance();
        if (closed) return;

        var handle = extractLoggedHandle(document);
        if (handle === normalizeHandle(BLOCKED_HANDLE)) {
            if (!switching) trySwitchAccount();
        } else if (handle && recentSwitchAttempt()) {
            clearSwitchAttempt();
        }
    }

    function init() {
        // Adulto pelo domínio/link já no document-start: nem deixa a página carregar.
        if (isAdultUrl(window.location.href)) { closeNow('adult', true); return; }

        // SPA: toda troca de rota re-checa o link (pushState/replaceState/popstate).
        ['pushState', 'replaceState'].forEach(function (method) {
            var original = window.history[method];
            if (typeof original !== 'function') return;
            window.history[method] = function () {
                var result = original.apply(this, arguments);
                checkUrl();
                return result;
            };
        });
        window.addEventListener('popstate', checkUrl);

        if (window.location.hostname && isXHost(window.location.hostname)) {
            // 1x/segundo só no X: valida saldo de minutos, procura a conta logada e re-checa link/título.
            xTimer = setInterval(checkX, 1000);
            checkX();
        }

        function onReady() {
            watchTitle();
            checkTitle();
            if (isXHost(window.location.hostname)) checkX();
            if (document.getElementById('rotina-twitter-dml')) {
                syncRotinaBridge();
                setInterval(syncRotinaBridge, 2000);
            }
        }

        if (document.readyState === 'loading') {
            document.addEventListener('DOMContentLoaded', onReady, { once: true });
        } else {
            onReady();
        }
        window.addEventListener('load', function () { watchTitle(); checkTitle(); });
    }

    init();
})();
