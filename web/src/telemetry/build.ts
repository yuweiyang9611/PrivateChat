declare const __APP_BUILD__: string | undefined

/**
 * 这份网页是什么时候构建的（UTC，yyyyMMddHHmm，vite.config.ts 里注入）。遥测里用它分清"哪一版网页报的"：
 * 更新是提示式的，旧页面可能跑很久。开发、单元测试里没有注入，是 'dev'。
 */
export const APP_BUILD: string = typeof __APP_BUILD__ === 'string' ? __APP_BUILD__ : 'dev'
