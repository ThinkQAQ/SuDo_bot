import asyncio
import functools
import queue
import disnake
from disnake import FFmpegPCMAudio
from disnake.ext import commands
from youtube_dl import YoutubeDL
from core.any import CogExtension
from util.i18n import L, resolve_locale, t

playlist = queue.Queue()
download_queue = queue.Queue()
play_next_song = asyncio.Event()


# only supports one guild play music at one time
class Music(CogExtension):
    async def raw_search(self, query):
        loop = self.bot.loop
        with YoutubeDL({"extract_flat": True, "noplaylist": True, "quiet": True, "default_search": "ytsearch"}) as ydl:
            partial = functools.partial(ydl.extract_info, query, download=False)
            info = await loop.run_in_executor(None, partial)
        if "_type" in info:
            if info["_type"] == "playlist":
                return (2, info)  # playlist
            else:
                if "id" in info:
                    return (0, info)  # a video but in list
                else:
                    return (1, info)  # is ytsearch
        else:
            return (0, info)  # only single video

    async def get_video(self, query):
        loop = self.bot.loop
        with YoutubeDL({"format": "bestaudio", "noplaylist": True, "quiet": True, "default_search": "ytsearch"}) as ydl:
            partial = functools.partial(ydl.extract_info, query, download=False)
            info = await loop.run_in_executor(None, partial)
        if "entries" in info:
            return (info["entries"][0], info["entries"][0]["url"])
        else:
            return (info, info["url"])

    @staticmethod
    async def join(inter, voice):
        channel = inter.author.voice.channel

        if voice and voice.is_connected():
            await voice.move_to(channel)
        else:
            voice = await channel.connect()
        return voice

    async def player(self, inter, locale: str | None = None):
        resolved_locale = locale or resolve_locale(inter)
        FFMPEG_OPTS = {"before_options": "-reconnect 1 -reconnect_streamed 1 -reconnect_delay_max 5", "options": "-vn"}
        voice = disnake.utils.get(self.bot.voice_clients, guild=inter.guild)
        voice = await self.join(inter, voice)
        event = asyncio.Event()
        event.set()
        while True:
            await event.wait()
            event.clear()
            if playlist.empty():
                await inter.followup.send(t(resolved_locale, "reply.play.queue_finished"))
                break
            if not voice.is_connected():
                playlist.queue.clear()
                download_queue.queue.clear()
                break
            video, source = playlist.get()
            await inter.followup.send(t(resolved_locale, "reply.play.now_playing", title=video["title"]))
            voice.play(FFmpegPCMAudio(source, **FFMPEG_OPTS), after=lambda e: event.set())
            if not download_queue.empty():
                video, source = await self.get_video(download_queue.get())
                playlist.put((video, source))

    async def check(self, query):
        if playlist.empty() and not download_queue.empty():
            download_queue.put(query)
            video, source = await self.get_video(download_queue.get())
            playlist.put((video, source))
        elif playlist.empty() and download_queue.empty():
            video, source = await self.get_video(query)
            playlist.put((video, source))
        else:
            download_queue.put(query)

    @commands.slash_command(
        name=L("cmd.play.name", default="play"),
        description=L("cmd.play.desc"),
        dm_permission=False,
    )
    async def play(
        self,
        inter,
        query: str = commands.Param(
            name=L("opt.play.query.name", default="yt網址或歌名"),
            description=L("opt.play.query.desc"),
        ),
    ):
        locale = resolve_locale(inter)
        if inter.author.voice is None:
            await inter.response.send_message(t(locale, "reply.play.join_voice_first"), ephemeral=True)
            return
        playing = False
        for vc in self.bot.voice_clients:
            if vc.guild.id == inter.guild.id:
                if vc.channel.id != inter.author.voice.channel.id:
                    await inter.response.send_message(
                        t(locale, "reply.play.in_use_elsewhere", channel_id=vc.channel.id)
                    )
                    return
                else:
                    playing = True
                    break
        await inter.response.defer()

        if playing:
            display_title = query
            query_type, info = await self.raw_search(query)
            if query_type == 0:
                display_title = info.get("title") or query
                video_url = "https://www.youtube.com/watch?v=" + info["id"]
                await self.check(video_url)
            elif query_type == 1:
                await self.check(query)
            elif query_type == 2:
                display_title = info.get("title") or query
                first = True
                for entry in info["entries"]:
                    video_url = "https://www.youtube.com/watch?v=" + entry["id"]
                    if first:
                        await self.check(video_url)
                        first = False
                    else:
                        download_queue.put(video_url)
            await inter.followup.send(t(locale, "reply.play.queued", query=display_title))
        else:
            query_type, info = await self.raw_search(query)
            if query_type == 0:
                video_url = "https://www.youtube.com/watch?v=" + info["id"]
                video, source = await self.get_video(video_url)
                playlist.put((video, source))
                await self.player(inter, locale)
            elif query_type == 1:
                video, source = await self.get_video(query)
                playlist.put((video, source))
                await self.player(inter, locale)
            elif query_type == 2:
                first = True
                for entry in info["entries"]:
                    video_url = "https://www.youtube.com/watch?v=" + entry["id"]
                    if first:
                        video, source = await self.get_video(video_url)
                        playlist.put((video, source))
                        first = False
                    else:
                        download_queue.put(video_url)
                await self.player(inter, locale)


def setup(bot):
    bot.add_cog(Music(bot))
