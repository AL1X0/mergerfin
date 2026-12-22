"""New settings: shown with the right value, saved, and still there after a reload. Run inside the mfe2e network."""
import json, sys, urllib.request
from playwright.sync_api import sync_playwright
B, PID = "http://b:8096", "7f3b9c42-6a1e-4b8d-9e2a-5c1f8a3d7b01"
KEYS = {"#mfEpisodeImages": "UseRemoteEpisodeImages", "#mfExcludeIntroSkipper": "ExcludeFromIntroSkipper"}
fails, errors = 0, []
def check(ok, n):
    global fails; print(("OK   " if ok else "FAIL ") + n); fails += not ok
with sync_playwright() as p:
    br = p.chromium.launch(); pg = br.new_page(viewport={"width": 1300, "height": 900}, locale="fr-FR"); pg.on("pageerror", lambda e: errors.append(str(e)))
    pg.goto(B + "/web/"); pg.wait_for_selector("#txtManualName", timeout=30000)
    pg.fill("#txtManualName", "admin"); pg.fill("#txtManualPassword", "e2e-pass"); pg.keyboard.press("Enter"); pg.wait_for_url("**/home*", timeout=20000)
    cfg = lambda: pg.evaluate(f"ApiClient.getPluginConfiguration('{PID}')")
    def openpage():
        pg.goto("about:blank"); pg.goto(B + "/web/#/configurationpage?name=MergerFin"); pg.wait_for_selector(".mf-tab[data-tab=settings]", timeout=20000); pg.wait_for_timeout(1500); pg.click(".mf-tab[data-tab=settings]")
    openpage(); before = cfg()
    check(all(pg.is_checked(s) == before[k] for s, k in KEYS.items()), "réglages : cases conformes à la config")
    for s in KEYS: pg.locator(f"label:has({s})").click()
    pg.click("#mfSettingsForm button[type=submit]"); pg.wait_for_timeout(1500); mid = cfg()
    check(all(mid[k] == (not before[k]) for k in KEYS.values()), "réglages : enregistrés")
    openpage(); check(all(pg.is_checked(s) == mid[k] for s, k in KEYS.items()), "réglages : gardés après rechargement")
    diff = {k for k in before if before[k] != mid[k]} - set(KEYS.values()) - {"ShowServerInTagline"}  # legacy, derived from ServerBadgeMode by the page, read by nothing
    check(not diff, f"réglages : aucun autre réglage modifié {diff or ''}")
    for s in KEYS: pg.locator(f"label:has({s})").click()
    pg.click("#mfSettingsForm button[type=submit]"); pg.wait_for_timeout(1000)
    pg.screenshot(path="/e/reglages-0.1.20.png", full_page=True)
    check(not [e for e in errors if "mf" in e.lower() or "mergerfin" in e.lower()], f"page : aucune erreur JavaScript de MergerFin ({len(errors)} au total)")
sys.exit(fails)
