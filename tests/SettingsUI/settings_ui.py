"""Run with Python + Selenium 4, CHROME_BIN and matching CHROMEDRIVER.
Start the isolated Vue preview on loopback first. Run from the worktree root.
"""
import os
from pathlib import Path
from tempfile import TemporaryDirectory

from selenium import webdriver
from selenium.webdriver.chrome.service import Service
from selenium.webdriver.common.by import By
from selenium.webdriver.common.keys import Keys
from selenium.webdriver.support.ui import WebDriverWait

URL = "http://127.0.0.1:" + str(int(os.environ.get("PREVIEW_PORT", "4187")))
ARTIFACTS = Path("artifacts").resolve()


def viewport(driver, width, height, scheme):
    driver.execute_cdp_cmd("Emulation.setDeviceMetricsOverride", {
        "width": width, "height": height, "deviceScaleFactor": 1, "mobile": False,
    })
    driver.execute_cdp_cmd("Emulation.setEmulatedMedia", {
        "features": [{"name": "prefers-color-scheme", "value": scheme}],
    })


def check_layout(driver):
    assert driver.execute_script("""
        const doc = document.documentElement;
        const main = document.querySelector('main');
        return doc.scrollWidth <= doc.clientWidth && doc.scrollHeight <= doc.clientHeight
            && main.scrollWidth <= main.clientWidth;
    """), "Unexpected viewport overflow"


def run(driver):
    wait = WebDriverWait(driver, 8, poll_frequency=0.05)
    def element(selector):
        return driver.find_element(By.CSS_SELECTOR, selector)

    def status():
        return element("footer [role=status]").text

    def layout():
        return driver.execute_script("""
            const rects = Array.from(document.querySelectorAll('main button, footer'), el => {
                const {x,y,width,height} = el.getBoundingClientRect();
                return [x,y,width,height];
            });
            return [rects, document.querySelector('main').scrollTop, document.activeElement.id];
        """)

    def overview():
        element(".back-link").click()

    viewport(driver, 960, 680, "dark")
    driver.get(URL)
    wait.until(lambda _: len(driver.find_elements(By.CSS_SELECTOR, "[role=switch]:enabled")) == 6)
    assert element(".count").text == "已开启 2 / 6"
    for width, height, scheme, filename in [
        (960, 680, "dark", "after-dark"), (960, 680, "light", "after-light"),
        (460, 480, "dark", "after-narrow"), (320, 480, "dark", None),
    ]:
        viewport(driver, width, height, scheme)
        wait.until(lambda _: ("dark" in element("html").get_attribute("class")) == (scheme == "dark"))
        check_layout(driver)
        if width == 460:
            assert driver.execute_script("""
                const viewport = document.querySelector('main').getBoundingClientRect();
                return [...document.querySelectorAll('[role=switch]')].every(el => {
                    const box = el.getBoundingClientRect();
                    return box.y >= viewport.y && box.bottom <= viewport.bottom;
                });
            """), "Six switches should be visible at the host minimum width"
        if filename:
            assert driver.save_screenshot(str(ARTIFACTS / (filename + ".png")))

    viewport(driver, 460, 480, "dark")
    element("body").send_keys(Keys.TAB)
    assert driver.switch_to.active_element.get_attribute("id") == "general-windowDragEnabled"
    assert driver.execute_script("return document.activeElement.matches(':focus-visible')")
    driver.switch_to.active_element.send_keys(Keys.SPACE)
    wait.until(lambda _: element(".count").text == "已开启 1 / 6")
    driver.switch_to.active_element.send_keys(Keys.TAB, Keys.ENTER)
    assert driver.switch_to.active_element.tag_name == "h1"
    assert not element("#rightClickResizeEnabled").is_enabled()
    element("#windowDragEnabled").click()
    assert element("#rightClickResizeEnabled").is_enabled()
    element("summary").send_keys(Keys.ENTER)
    element("#excludedApps").send_keys("example.exe")
    assert element(".exclusion-actions button").get_attribute("aria-disabled") == "false"
    element(".exclusion-actions button").click()
    wait.until(lambda _: "已应用" in status())
    overview()
    assert driver.switch_to.active_element.get_attribute("id") == "open-drag"
    element("input[value=win]").click()
    assert "Win" in element("#general-volumeScrollEnabled-hint").text
    element("#open-drag").click()
    assert not element("#preventAltWindowMenu").is_enabled()
    element("summary").click()
    assert element("#excludedApps").get_attribute("value") == "example.exe"
    overview()

    element("#open-find").click()
    assert not element("#doubleCtrlEnabled").is_enabled()
    element(".spotlight-preview button").click()
    assert "正在播放" in element(".spotlight-preview [role=status]").text
    element("#enabled").click()
    assert element("#doubleCtrlEnabled").is_enabled() and not element("#shakeThreshold").is_enabled()
    element("#shakeEnabled").click()
    assert element("#shakeThreshold").is_enabled()
    element("summary").click()
    assert len(driver.find_elements(By.CSS_SELECTOR, ".appearance-grid input:enabled")) == 6
    check_layout(driver)
    overview()
    element("#open-wrap").click()
    mode = element("#cursor-wrap-mode")
    assert not mode.is_enabled() and "环绕已关闭" in element("main").text
    element("#cursor-wrap-enabled").click()
    assert mode.is_enabled() and "环绕已激活" in element("main").text
    element("[aria-live=polite] + button").click()
    wait.until(lambda _: "环绕已暂停" in element("main").text)
    overview()
    assert "已暂停" in element("#cursorWrap-enabled-hint").text
    print("PASS overview, light/dark, 320/460/960px, keyboard, dependencies, preview and exclusion edits")

    mock = Path(__file__).with_name("mock-host.js").read_text(encoding="utf-8")
    driver.execute_cdp_cmd("Page.addScriptToEvaluateOnNewDocument", {"source": mock})
    driver.refresh()
    wait.until(lambda _: "重新读取" in element("footer").text)
    assert not element("#general-windowDragEnabled").is_enabled()
    element("footer button").click()
    wait.until(lambda _: element("#general-windowDragEnabled").is_enabled())
    control = element("#general-taskbarShowDesktopEnabled")
    driver.execute_script("arguments[0].focus(); arguments[0].scrollIntoView({block:'center'})", control)
    initial = layout()
    control.send_keys(Keys.SPACE)
    wait.until(lambda _: "正在保存" in status())
    assert layout() == initial
    wait.until(lambda _: "请重试" in status())
    assert layout() == initial and control.get_attribute("aria-checked") == "false"
    assert driver.execute_script("const e=document.querySelector('footer [role=status]'); return e.scrollHeight > e.clientHeight")
    assert driver.save_screenshot(str(ARTIFACTS / "feedback-error.png"))
    control.send_keys(Keys.SPACE)
    wait.until(lambda _: "已保存" in status())
    assert layout() == initial and control.get_attribute("aria-checked") == "true"
    wait.until(lambda _: "开关更改自动保存" in status())
    assert layout() == initial
    print("PASS mocked load retry, pending save, long error, rollback, successful retry and feedback expiry")
    print("PASS unchanged control rectangles, focus and scroll across all save states")


if __name__ == "__main__":
    ARTIFACTS.mkdir(exist_ok=True)
    with TemporaryDirectory(dir=ARTIFACTS) as profile:
        options = webdriver.ChromeOptions()
        options.binary_location = os.environ["CHROME_BIN"]
        options.add_argument("--headless=new")
        options.add_argument("--disable-background-networking")
        options.add_argument("--disable-sync")
        options.add_argument("--user-data-dir=" + profile)
        with webdriver.Chrome(service=Service(os.environ["CHROMEDRIVER"]), options=options) as driver:
            run(driver)
