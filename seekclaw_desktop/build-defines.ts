export const acpBuildFlag = {
  __SEEKCLAW_ENABLE_ACP__: JSON.stringify(process.env.SEEKCLAW_ENABLE_ACP !== 'false')
}
