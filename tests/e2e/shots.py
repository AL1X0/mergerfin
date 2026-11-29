import asyncio, json, sys, urllib.request
from playwright.async_api import async_playwright
B = "http://b:8096"
def api(path, tok):
    r = urllib.request.Request(B + path, headers={"Authorization": f'MediaBrowser Token="{tok}"'})
    return json.load(urllib.request.urlopen(r))
async def main():
    tok = open("/e/Belka-test.token").read().strip()
    uid = api("/Users", tok)[0]["Id"]
    items = api("/Items?Recursive=true&IncludeItemTypes=Movie", tok)["Items"]
    ids = {i["Name"]: i["Id"] for i in items}
    async with async_playwright() as p:
        br = await p.chromium.launch()
        pg = await br.new_page(viewport={"width": 1400, "height": 900}, locale="fr-FR")
        await pg.goto(B + "/web/")
        await pg.wait_for_timeout(4000)
        await pg.fill("#txtManualName", "admin")
        await pg.fill("#txtManualPassword", "e2e-pass")
        await pg.keyboard.press("Enter")
        await pg.wait_for_timeout(5000)
        for name, f in (("Big Buck Bunny", "fiche-bbb"), ("MOVI001", "fiche-movi")):
            await pg.goto(f"{B}/web/#/details?id={ids[name]}")
            await pg.wait_for_timeout(5000)
            await pg.screenshot(path=f"/e/{f}.png")
        await pg.goto(B + "/web/#/configurationpage?name=MergerFin")
        await pg.wait_for_timeout(6000)
        await pg.screenshot(path="/e/config-serveurs.png", full_page=True)
        for tab, f in (("settings", "config-reglages"), ("identify", "config-identifier")):
            await pg.click(f".mf-tab[data-tab={tab}]")
            await pg.wait_for_timeout(1500)
            await pg.screenshot(path=f"/e/{f}.png", full_page=True)
        await br.close()
asyncio.run(main())
