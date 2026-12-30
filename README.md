# HoboBike — Hardcore Multiplayer Bicycle Mod for *Hobo: Tough Life*

[![License: MIT](https://img.shields.io/badge/License-MIT-green.svg)](LICENSE)

A gameplay-first, multiplayer-ready **BepInEx 6 (IL2CPP x64)** bicycle mod for **Hobo: Tough Life**, available in two independent editions: **English (`en-US`)** and **Simplified Chinese (`zh-CN`)**.

> **中文简介见下方 / [跳转到中文说明](#中文说明)**

---

## Highlights (English)

- **Progression-Integrated World Spawns**: Complete Anton's first vanilla bicycle-stealing quest to unlock persistent citywide bicycle spawns across 23 curated spots (automatically rotates untouched wild bikes so the city stays fresh).
- **4 Distinct Bicycle Tiers & Custom Articulated Models**:
  - **Rusty**, **Street**, **Sport**, and **Luxury** frames — each with randomized stats (top speed, hill climbing, agility, durability, appraised value), 4 liveries (including a clean laundered repaint), spinning wheels, turning handlebars, crank/pedal animation, bell, and headlamp.
- **Immersive First-Person Riding**:
  - Full skinned cycling rider body with per-bike handlebar grips and pedal kinematics.
  - `A / D` steering with smooth camera turn follow, progressive edge-resistance free look, momentum/airtime physics, and low-stamina cruising (configurable).
- **2 Custom Real-Time Lockpicking Minigames** (world does not pause; `Esc` cancels cleanly):
  - **Planetary Dial Lock**: Linked multi-ring gear combinations with variable ratios and tactile probes.
  - **Armored Pin-Tumbler U-Lock**: Dynamic tension sweet-spot + precision shear-line pin picking with Lockpick stress audio cues.
  - Supports **Willpower** force-unlock aligned with vanilla mechanics.
- **Vanilla-Integrated Police & Witness Enforcement**:
  - Picking locks in sight triggers native police/witness warnings, monitoring, and confrontation.
  - Riding a hot (stolen) bike in front of patrol cops triggers immediate pursuit; parked stolen bikes are inspected and impounded.
  - Getting caught confiscates the illegal bike, deducts a value-based crown fine, and converts any unpaid shortfall into extended vanilla jail time and Morale loss.
- **Native Anton Dialogue Integration**:
  - Seamlessly extends Anton's vanilla conversation menu with **Launder & Repaint**, **Fence Stolen Bike**, **Full Repair**, and **Manage Bicycles** (store up to **3** laundered bikes safely with Anton, own up to **4** total laundered bikes, retrieve/sell anytime, and custom-name your bikes with `N`).
- **Full Co-op Multiplayer Support**:
  - Host-authoritative P2P synchronization for world bikes, rider pose/animation, theft alerts, teammate riding permissions (`T`), owner call-police intervention (`E`), and Anton services.
  - **Cross-Edition Co-op Compatible**: Players running the English (`en-US`) and Chinese (`zh-CN`) editions can play together in the same lobby seamlessly.

## Installation

1. Install **BepInEx 6 (Unity IL2CPP x64)** into your *Hobo: Tough Life* game directory and launch the game once so BepInEx generates its `BepInEx\interop` folder.
2. Download **one** edition archive from [Releases](../../releases):
   - **English Edition**: `HoboBike-v1.0.0-en-US.zip`
   - **Simplified Chinese Edition (简体中文版)**: `HoboBike-v1.0.0-zh-CN.zip`
3. Extract the zip directly into your *Hobo: Tough Life* root folder (where `HoboRPG.exe` is located). The files will install to:
   ```text
   <Hobo Tough Life>\BepInEx\plugins\HoboBike\
     ├── HoboBike.dll
     ├── models\   (24 files)
     └── ui\       (15 files)
   ```
4. Launch the game. Configuration is generated automatically at `BepInEx\config\com.hobobike.mod.cfg`.
   - *Multiplayer note*: All players in a co-op session should install `HoboBike` (either edition works together).

## Controls

| Action | Default Key |
| :--- | :---: |
| Mount / Dismount / Lockpick / Call Police on Thief | `E` |
| Pedal / Steer | `W` `A` `S` `D` |
| Sprint Pedal / Brake | `Shift` / `Space` |
| Ring Bell / Toggle Headlamp | `B` / `F` |
| Toggle Teammate Riding Permission (owned bike) | `T` |
| Rename Owned Bicycle | `N` |
| Upright / Unstick Nearby Parked Bike | `R` |
| Field-Repair Broken Chain (5 cr, <30% durability) | `G` |
| Cancel Lockpicking / Close Modal | `Esc` |

## Building from Source

Requires **.NET 6+ / .NET 8 SDK** and a local *Hobo: Tough Life* installation with BepInEx 6 IL2CPP initialized.

```powershell
# Build & test the independent English edition
dotnet build HoboBike.sln -c Release -p:HoboBikeEdition=EN -p:GameDir="D:\Steam\steamapps\common\Hobo Tough Life" --no-incremental
dotnet test tests\HoboBike.Tests\HoboBike.Tests.csproj -c Release -p:HoboBikeEdition=EN --no-build

# Build & test the independent Chinese edition
dotnet build HoboBike.sln -c Release -p:HoboBikeEdition=ZH -p:GameDir="D:\Steam\steamapps\common\Hobo Tough Life" --no-incremental
dotnet test tests\HoboBike.Tests\HoboBike.Tests.csproj -c Release -p:HoboBikeEdition=ZH --no-build

# Or build, test, and package both Release zips at once
.\build-release.ps1 -Version "1.0.0" -GameDir "D:\Steam\steamapps\common\Hobo Tough Life"
```

---

<a id="中文说明"></a>

## 中文说明

**HoboBike** 是一款面向《乞丐模拟器（Hobo: Tough Life）》的硬核联机自行车模组，基于 **BepInEx 6 (IL2CPP x64)** 开发，提供**简体中文版（`zh-CN`）**与**独立英文版（`en-US`）**两个完全独立编译的发行包（联机可跨语言互通）。

### 核心玩法与特性

- **贴合原版进度**：完成安东的首次原版偷自行车任务后，全城 23 个点位将持续刷新带锁自行车，并自动轮换长时间未动过的野生车辆。
- **4 档品质 + 独立建模动画**：破旧 / 街头 / 运动 / 豪华四档自行车，随机生成极速、爬坡、敏捷、耐久与估值属性；具备车轮转动、车把转向、脚踏与真实人物骑行姿势、车铃与夜间车灯。
- **双模式高难度实时开锁小游戏**（世界不暂停，按 `Esc` 可随时中止）：
  - **行星差速拨盘锁**：多环联动配速机关 + 侧向探针校验。
  - **重型 U 型弹子锁**：动态漂移张力绿区 + 精细弹子剪切线 + 发夹应力音效提示。
  - 支持与原版一致的**毅力强开**机制。
- **原版警察与目击者联动**：
  - 当众撬锁接入原版巡警及目击路人喊话、监视与阻拦机制；
  - 骑乘未洗白黑车被巡警目击会立刻追捕；路边违停黑车会被巡警盘查并没收；
  - 被捕后没收黑车并按估值罚款，现金不足自动折算为原版坐牢加刑与士气惩罚。
- **安东原生对话深度融入**：
  - 直接集成进安东的原版对话菜单：提供**洗白改漆**、**销赃卖车**、**全面维修**以及**车辆管理**（个人最多拥有 4 辆洗白车，可在安东处花克朗安全保管最多 3 辆，支持 `N` 键自定义命名、随时取出与出售）。
- **完整联机同步**：
  - 主机权威同步全城车辆、远程玩家骑行姿态、偷车警报、队友借骑权限（`T`）与车主现场报警（`E`）。

### 安装步骤

1. 先在《乞丐模拟器》游戏目录安装 **BepInEx 6 (Unity IL2CPP x64)**，并运行一次游戏以生成 `BepInEx\interop` 目录。
2. 前往 [Releases](../../releases) 下载对应版本压缩包：
   - **简体中文版**：`HoboBike-v1.0.0-zh-CN.zip`
   - **独立英文版**：`HoboBike-v1.0.0-en-US.zip`
3. 将压缩包直接解压到游戏根目录（`HoboRPG.exe` 所在目录），确保目录结构为：
   ```text
   <Hobo Tough Life>\BepInEx\plugins\HoboBike\
     ├── HoboBike.dll
     ├── models\
     └── ui\
   ```
4. 启动游戏即可游玩；配置文件会自动生成在 `BepInEx\config\com.hobobike.mod.cfg`。

## License

Released under the [MIT License](LICENSE).
