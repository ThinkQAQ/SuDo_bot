from datetime import datetime
import json
import os
import tempfile
import traceback
import disnake
from disnake.ext import commands
import disnake.ext.commands.errors as err
from core.any import CogExtension
from util.i18n import L, resolve_locale, t

with open("json/setting.json", "r", encoding="utf-8") as f:
    data = json.load(f)
    debug = data["debug"] if "debug" in data else 0


class ErrorHandle(CogExtension):
    @staticmethod
    def store_channel_data():
        with open("json/setting.json", "w", encoding="utf-8") as file:
            json.dump(data, file, indent=4, ensure_ascii=False)

    @staticmethod
    async def _send_error_reply(inter, message: str) -> None:
        try:
            if inter.response.is_done():
                await inter.followup.send(message, ephemeral=True)
            else:
                await inter.response.send_message(message, ephemeral=True)
        except Exception:
            pass

    @commands.slash_command(
        name=L("cmd.set_debug_ch.name", default="set_debug_ch"),
        description=L("cmd.set_debug_ch.desc"),
    )
    @commands.is_owner()
    async def set_debug_ch(
        self,
        inter,
        guild_id: int = commands.Param(
            name=L("opt.common.guild_id.name", default="伺服器id"),
            description=L("opt.set_debug_ch.guild_id.desc"),
            large=True,
        ),
        channel_id: int = commands.Param(
            name=L("opt.common.channel_id.name", default="頻道id"),
            description=L("opt.set_debug_ch.channel_id.desc"),
            large=True,
        ),
    ):
        locale = resolve_locale(inter)
        guild = self.bot.get_guild(guild_id)

        if guild is None:
            await inter.response.send_message(t(locale, "common.guild_not_found"))
            return
        if guild.get_channel(channel_id) is None:
            await inter.response.send_message(t(locale, "common.channel_not_found"))
            return

        data["debug"] = {"debug_guild": str(guild_id), "debug_channel": str(channel_id)}
        global debug
        debug = data["debug"]
        self.store_channel_data()
        await inter.response.send_message(t(locale, "common.setup_success"))

    @commands.Cog.listener()
    async def on_command_error(self, ctx, error):
        if debug == 0:
            return
        guild = self.bot.get_guild(int(debug["debug_guild"]))
        debug_ch = guild.get_channel(int(debug["debug_channel"])) if guild is not None else None
        if hasattr(ctx.command, "on_error"):
            return
        if isinstance(error, err.MissingRequiredArgument):
            await ctx.send("缺少參數,可以用help確認用法")
        elif isinstance(error, err.CommandNotFound):
            await ctx.send("沒有這條指令,可以用help確認是否打錯字")
        elif isinstance(error, err.MissingPermissions):
            await ctx.send("沒有權限使用這條指令")
        elif debug_ch is not None:
            err_msg = "".join(traceback.format_exception(error))
            cmd_name = getattr(ctx.command, "name", "unknown")
            await debug_ch.send("```ps\n[\nAn error occurred in command " + cmd_name + "\n" + err_msg + "]```")

    @commands.Cog.listener()
    async def on_slash_command_error(self, inter, error):
        if hasattr(inter.application_command, "on_error"):
            return

        locale = resolve_locale(inter)
        if isinstance(error, err.CommandOnCooldown):
            seconds_text = f"{max(0.1, float(getattr(error, 'retry_after', 0.0))):.1f}"
            await self._send_error_reply(inter, t(locale, "error.cooldown", seconds=seconds_text))
            return
        if isinstance(error, err.MissingPermissions):
            await self._send_error_reply(inter, t(locale, "error.missing_permissions"))
            return
        if isinstance(error, err.BotMissingPermissions):
            await self._send_error_reply(inter, t(locale, "error.bot_missing_permissions"))
            return
        if isinstance(error, err.NotOwner):
            await self._send_error_reply(inter, t(locale, "error.not_owner"))
            return
        if isinstance(error, err.NoPrivateMessage):
            await self._send_error_reply(inter, t(locale, "error.no_private_message"))
            return
        if isinstance(error, (err.BadArgument, err.UserInputError)):
            await self._send_error_reply(inter, t(locale, "error.bad_argument"))
            return

        await self._send_error_reply(inter, t(locale, "error.unexpected"))

        if debug == 0:
            return
        guild = self.bot.get_guild(int(debug["debug_guild"]))
        debug_ch = guild.get_channel(int(debug["debug_channel"])) if guild is not None else None
        if debug_ch is None:
            return

        err_msg = "".join(traceback.format_exception(error))
        if len(err_msg) > 1900:
            err_file_name = f"error_{datetime.strftime(datetime.now(), '%Y_%m_%d_%H_%M_%S')}.txt"
            fd, tmp_path = tempfile.mkstemp(prefix="sudo_err_", suffix=".txt")
            try:
                with os.fdopen(fd, "w", encoding="utf-8") as err_file:
                    err_file.write(err_msg)
                with open(tmp_path, "rb") as err_file:
                    await debug_ch.send(file=disnake.File(err_file, filename=err_file_name))
            finally:
                if os.path.exists(tmp_path):
                    try:
                        os.remove(tmp_path)
                    except OSError:
                        pass
        else:
            cmd_name = getattr(inter.application_command, "name", "unknown")
            await debug_ch.send("```ps\n[\nAn error occurred in command " + cmd_name + "\n" + err_msg + "]```")


def setup(bot):
    bot.add_cog(ErrorHandle(bot))
