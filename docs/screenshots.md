[返回 Novelist 首页](../README.md) · [English](screenshots-en.md)

# Novelist 界面导览

[写作与审阅](#写作与审阅) · [窄窗布局](#窄窗布局) · [参考书与作者包](#参考书与作者包) · [文本模型与向量检索](#文本模型与向量检索) · [外观主题](#外观主题)

截图来自 Novelist 桌面应用，书稿和模型回复均为离线示例。点击图片可放大查看。

## 写作与审阅

在《雾港夜话》的第四章，船票背面写着「别上第二条船」。看看助手怎样评价这处悬念，或切到「专注」继续写。按 Esc 恢复两侧面板。

| 青瓷 · 浅色写作区 | 夜航 · 深色写作区 |
|:---:|:---:|
| [![目录、正文和助手对船票悬念的建议](../assets/screenshots/writing-light.png)](../assets/screenshots/writing-light.png) | [![夜航主题下的「雨落码头」和助手回复](../assets/screenshots/writing-dark.png)](../assets/screenshots/writing-dark.png) |

| 专注写作 | 版本历史 |
|:---:|:---:|
| [![暖纸主题下仅保留正文编辑区](../assets/screenshots/focus.png)](../assets/screenshots/focus.png) | [![第四章的提交记录、变更文件和只读差异](../assets/screenshots/history.png)](../assets/screenshots/history.png) |

| 角色设定 | 写作技能 |
|:---:|:---:|
| [![周叙和林岚的身份与性格，以及关系图入口](../assets/screenshots/characters.png)](../assets/screenshots/characters.png) | [![正文旁的内置写作技能列表](../assets/screenshots/skills.png)](../assets/screenshots/skills.png) |

## 窄窗布局

窗口缩到 960 × 640 时，仍可对照正文和助手。打开编辑区底部的「历史」，选中提交和文件，就能在下方查看改动。

| 章节与助手 | 提交与差异 |
|:---:|:---:|
| [![窄窗中并排显示目录、章节和写作助手](../assets/screenshots/writing-narrow.png)](../assets/screenshots/writing-narrow.png) | [![窄窗中的提交列表、文件列表和下方的逐行差异](../assets/screenshots/history-narrow.png)](../assets/screenshots/history-narrow.png) |

## 参考书与作者包

在「语料 → 制作」选择「全书拆章」。先核对预览里的章节边界，再点「确认并建立画像」。

[![《渡口来信》的两章拆分结果，等待确认](../assets/screenshots/chapter-preview.png)](../assets/screenshots/chapter-preview.png)

把截止章设为 1，就能查看阿七在第一章的经历和收起信前后发生的事，避免看到后文。

| 人物变化 | 剧情因果 |
|:---:|:---:|
| [![按姓名、别名或编号查询人物经历、认知和关系](../assets/screenshots/character-profile.png)](../assets/screenshots/character-profile.png) | [![追溯阿七收起信前后的对话和动作](../assets/screenshots/events.png)](../assets/screenshots/events.png) |

**从情节看写法**　阿七被问起信的来历，收起信却没有回答。[作者画像](architecture/03-ux-information-architecture-and-workflows.md#参考书画像)把「用动作代替回答」这条观察和原文放在一起。核对后，可以在[作者包](architecture/03-ux-information-architecture-and-workflows.md#用作者包创作)里调整对白的参考强度。

<p align="center">
  <a href="../assets/screenshots/author-profile.png"><img src="../assets/screenshots/author-profile.png" width="58%" alt="作者画像中的对白写法和第一章原文依据" /></a>
  <a href="../assets/screenshots/author-pack.png"><img src="../assets/screenshots/author-pack.png" width="38%" alt="作者包的作品默认值和单章设置，可分别调整笔触、人物、剧情、对白和节奏" /></a>
</p>

## 文本模型与向量检索

在「设置 → 文本模型」核对请求地址，测试连接。拆章、画像和作者包需要支持工具调用的文本模型，无需向量模型。要按语义查找前文，可在「向量检索」选择本地或在线服务。

| 文本模型 | 接口格式 |
|:---:|:---:|
| [![DeepSeek 供应商的请求地址、模型列表和测试连接按钮](../assets/screenshots/text-models.png)](../assets/screenshots/text-models.png) | [![自定义供应商的 API 格式菜单和请求地址预览](../assets/screenshots/api-formats.png)](../assets/screenshots/api-formats.png) |

| 添加模型 | 工具调用 |
|:---:|:---:|
| [![模型 ID、显示名称、上下文窗口和输出上限](../assets/screenshots/add-model.png)](../assets/screenshots/add-model.png) | [![高级配置中的检测工具按钮和工具调用开关](../assets/screenshots/model-tools.png)](../assets/screenshots/model-tools.png) |

| 本地 ONNX | 在线向量服务 |
|:---:|:---:|
| [![本地 BGE Small 中文模型和词表配置](../assets/screenshots/embedding-local.png)](../assets/screenshots/embedding-local.png) | [![在线向量服务的端点、密钥和模型 ID 输入框](../assets/screenshots/embedding-online.png)](../assets/screenshots/embedding-online.png) |

## 外观主题

在「设置 → 外观主题」预览同一段正文。标题栏的日月按钮可以在上次使用的浅色和深色主题之间切换。

| 青瓷 | 夜航 |
|:---:|:---:|
| [![青瓷主题正文预览](../assets/screenshots/theme-jade.png)](../assets/screenshots/theme-jade.png) | [![夜航主题正文预览](../assets/screenshots/theme-night.png)](../assets/screenshots/theme-night.png) |

| 暖纸 | 松墨 |
|:---:|:---:|
| [![暖纸主题正文预览](../assets/screenshots/theme-paper.png)](../assets/screenshots/theme-paper.png) | [![松墨主题正文预览](../assets/screenshots/theme-pine.png)](../assets/screenshots/theme-pine.png) |

| 云雾 | 暮紫 |
|:---:|:---:|
| [![云雾主题正文预览](../assets/screenshots/theme-mist.png)](../assets/screenshots/theme-mist.png) | [![暮紫主题正文预览](../assets/screenshots/theme-iris.png)](../assets/screenshots/theme-iris.png) |
